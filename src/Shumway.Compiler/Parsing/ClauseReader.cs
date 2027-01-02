using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;

namespace Shumway.Compiler.Parsing;

/// <summary>
/// Reads a Prolog source one clause at a time. Each iteration of
/// <see cref="ReadAll"/> parses the next clause (up to and including the
/// terminating dot) and yields a <see cref="Clause"/>. The reader owns an
/// <see cref="OperatorTable"/> and executes <c>:- op(...)</c> directives in place
/// the moment they're recognised, so operator declarations affect the parsing of
/// every subsequent clause in the same source — matching the standard Prolog
/// consult semantics.
///
/// <para>Other directives (<c>:- dynamic</c>, <c>:- public</c>, etc.) are recognised
/// only insofar as they're classified <see cref="ClauseKind.Directive"/>; their
/// effects on the predicate table are deferred to the consult/compile pass.</para>
/// </summary>
public sealed class ClauseReader
{
    private readonly Parser _parser;
    private OperatorTable _operators;

    /// <summary>ADR-046 — maps a module name to its operator layer (a table
    /// parented by the base/user table this reader started with). Set by the
    /// embedding consult and the shmo compiler; when null, a
    /// <c>:- module/2</c> directive keeps the current table (legacy global
    /// behaviour).</summary>
    public Func<string, OperatorTable>? ModuleLayerProvider;

    /// <summary>The table the reader is currently parsing with — the module
    /// layer after a <c>:- module/2</c> switch, else the table it was
    /// constructed with. The consult pipeline injects imported operators
    /// here when a mid-file <c>use_module</c> brings some in.</summary>
    public OperatorTable CurrentOperators => _operators;
    private readonly PrologFlags _flags;

    public ClauseReader(string source)
        : this(new global::Shumway.Compiler.Lexer.Lexer(source), OperatorTable.Default())
    {
    }

    public ClauseReader(global::Shumway.Compiler.Lexer.Lexer lexer, OperatorTable operators)
        : this(lexer, operators, new PrologFlags())
    {
    }

    public ClauseReader(
        global::Shumway.Compiler.Lexer.Lexer lexer,
        OperatorTable operators,
        PrologFlags flags)
    {
        ArgumentNullException.ThrowIfNull(lexer);
        ArgumentNullException.ThrowIfNull(operators);
        ArgumentNullException.ThrowIfNull(flags);
        _operators = operators;
        _flags = flags;
        // The flag affects lexing ($...$ atoms, #line markers),
        // so the lexer adopts the caller's setting up front; the
        // set_prolog_flag directive (below) can also flip it mid-file.
        lexer.ArityCompat = flags.ArityCompat;
        lexer.DigitSeparators = flags.DigitSeparators;
        lexer.LenientQuoteCharLiteral = flags.LenientQuoteCharLiteral;
        lexer.LenientEscapes = flags.LenientEscapes;
        if (flags.ArityCompat) DefineArityCompatOperators(operators);
        _parser = new Parser(lexer, operators, flags);
    }

    /// <summary>Operators Arity sources rely on for their
    /// declaration directives. <c>:- extrn foo/3:far, bar/2.</c>
    /// declares external predicates; parsed like the other declaration
    /// prefixes (fx 1150) so the directive at least round-trips —
    /// downstream it's an unrecognised directive and surfaces as an
    /// arity_compat warning rather than a parse error.</summary>
    private static void DefineArityCompatOperators(OperatorTable operators)
        => operators.UseArityOperators(true);

    // ------------------------------------------------------------------
    // ISO 7.4.2.7 `:- include(File)`: the text of File stands where the
    // directive stood. The consumer decides which directives include (one in
    // a skipped conditional branch does not) and calls Include between two
    // clauses; this reader then reads the file with all its state: the
    // operators, the flags, the defines and the module layer in force, and
    // what the file's own directives change stays in force after it.
    // ------------------------------------------------------------------
    private List<string>? _includedFiles;

    /// <summary>Whether the text being read is in a branch conditional
    /// compilation keeps. Asked before a directive this reader applies as it
    /// reads (<c>op/3</c>, <c>set_prolog_flag/2</c>, <c>char_conversion/2</c>,
    /// <c>module/2</c>, <c>define/1</c>): one in a skipped branch changes
    /// nothing. The consumer answers it from the clauses it has taken, which
    /// are all the clauses before this one. Null: every branch is kept.</summary>
    public Func<bool>? Including;

    /// <summary>The file of the text being read now, when it is an included
    /// file; null while reading the source itself.</summary>
    public string? IncludedFile => _includedFiles is { Count: > 0 } f ? f[^1] : null;

    /// <summary>The included files being read, outermost first.</summary>
    public IReadOnlyList<string> IncludedFiles
        => (IReadOnlyList<string>?)_includedFiles ?? System.Array.Empty<string>();

    /// <summary>Reads <paramref name="lexer"/>, the text of
    /// <paramref name="file"/>, before the rest of the text being read.</summary>
    public void Include(global::Shumway.Compiler.Lexer.Lexer lexer, string file)
    {
        ArgumentNullException.ThrowIfNull(lexer);
        ArgumentNullException.ThrowIfNull(file);
        _parser.EnterText(lexer);
        (_includedFiles ??= new()).Add(file);
    }

    // At the end of the text being read: resumes the text that included it.
    private bool LeaveIncludedText()
    {
        if (!_parser.LeaveText()) return false;
        _includedFiles!.RemoveAt(_includedFiles.Count - 1);
        return true;
    }

    // A syntax error of an included file names it.
    private Term ReadClauseTermNamingTheFile()
    {
        try { return _parser.ReadClauseTerm(); }
        catch (ParseException pe) when (IncludedFile is { } file && pe.IncludedFile is null)
        {
            throw new ParseException(pe.Detail, pe.Position)
                { RepresentationFlaw = pe.RepresentationFlaw, IncludedFile = file };
        }
    }

    // ------------------------------------------------------------------
    // `:- define(...)`, Arity's macros (always active, not gated by
    // arity_compat). After the directive, a subterm of a later clause that
    // the macro's left side unifies with is replaced by its right side, and
    // what it gave is looked at again. The directive is consumed here: it
    // never reaches the compile/consult directive pass. An atom is probed by
    // name and a compound by name and arity, so a clause with none pays a
    // lookup a node.
    // ------------------------------------------------------------------
    private sealed class Define
    {
        public readonly Term Lhs, Rhs;
        /// <summary><c>Lhs is Rhs</c>: the right side is evaluated where the
        /// macro is used, and the number stands there.</summary>
        public readonly bool Computed;
        public readonly bool HasVariables;

        public Define(Term lhs, Term rhs, bool computed)
        {
            Lhs = lhs;
            Rhs = rhs;
            Computed = computed;
            HasVariables = HoldsVariable(lhs) || HoldsVariable(rhs);
        }

        private static bool HoldsVariable(Term term)
        {
            var pending = new Stack<Term>();
            pending.Push(term);
            while (pending.Count > 0)
            {
                Term t = pending.Pop();
                if (t is VarTerm) return true;
                if (t is CompoundTerm c)
                    foreach (Term arg in c.Args) pending.Push(arg);
            }
            return false;
        }
    }

    private Dictionary<string, Define>? _atomDefines;
    private Dictionary<(string Name, int Arity), Define>? _macroDefines;
    // A left side that is a number or a text: replaced where it stands.
    private List<(Term Lhs, Term Rhs)>? _otherDefines;

    private const string DefineForms =
        "define directive: expected :- define(TermA = TermB), define(Term is Expression), "
        + "define(Name/Arity =.. Term) or define(Name).";

    /// <summary>Recognises and records a <c>:- define(...)</c> directive.
    /// Returns true when the directive was consumed here (the caller drops
    /// it). Its forms are Arity's:
    /// <list type="bullet">
    /// <item><c>define(A = B)</c>: A is replaced by B. With arguments in A, a
    /// term A unifies with is replaced, with B's variables bound by it.</item>
    /// <item><c>define(A is E)</c>: as above, and E is evaluated where A is
    /// used; what cannot be evaluated gives <c>err</c>.</item>
    /// <item><c>define(N/A =.. T)</c>: N is T's name, A its arity, and each
    /// argument of T, an atom, its position.</item>
    /// <item><c>define(Name)</c>: Name is defined, and stands for 1.</item>
    /// </list>
    /// A macro is one for its name and arity: a later definition replaces it.
    /// Any other shape throws <see cref="ParseException"/>, an error
    /// diagnostic in the collecting path.</summary>
    private bool TryHandleDefineDirective(Clause clause)
    {
        if (clause.Term is not CompoundTerm d || d.Args.Length != 1) return false;
        if (d.Args[0] is not CompoundTerm { Functor: "define" } def) return false;
        if (def.Args.Length != 1) throw new ParseException(DefineForms, clause.Position);
        switch (def.Args[0])
        {
            case CompoundTerm { Functor: "=", Args: [var lhs, var rhs] }:
                AddDefine(lhs, rhs, computed: false, clause.Position);
                return true;
            case CompoundTerm { Functor: "is", Args: [var lhs, var expression] }:
                AddDefine(lhs, expression, computed: true, clause.Position);
                return true;
            case CompoundTerm { Functor: "=..", Args: [CompoundTerm { Functor: "/", Args: [AtomTerm name, AtomTerm arity] }, var shape] }
                    when shape is AtomTerm or CompoundTerm:
            {
                Term[] fields = shape is CompoundTerm c ? c.Args : Array.Empty<Term>();
                foreach (Term field in fields)
                    if (field is not AtomTerm) throw new ParseException(DefineForms, clause.Position);
                string shapeName = shape is CompoundTerm named ? named.Functor : ((AtomTerm)shape).Name;
                AddDefine(name, new AtomTerm(shapeName), computed: false, clause.Position);
                AddDefine(arity, new IntTerm(fields.Length), computed: false, clause.Position);
                for (int i = 0; i < fields.Length; i++)
                    AddDefine(fields[i], new IntTerm(i + 1), computed: false, clause.Position);
                return true;
            }
            case AtomTerm flag:
                AddDefine(flag, new IntTerm(1), computed: false, clause.Position);
                return true;
            default:
                throw new ParseException(DefineForms, clause.Position);
        }
    }

    private void AddDefine(Term lhs, Term rhs, bool computed, SourcePosition position)
    {
        switch (lhs)
        {
            case AtomTerm atom:
                (_atomDefines ??= new Dictionary<string, Define>())[atom.Name] = new Define(lhs, rhs, computed);
                return;
            case CompoundTerm macro:
                (_macroDefines ??= new Dictionary<(string, int), Define>())[(macro.Functor, macro.Args.Length)]
                    = new Define(lhs, rhs, computed);
                return;
            case VarTerm:
                throw new ParseException(DefineForms, position);
        }
        _otherDefines ??= new List<(Term, Term)>();
        for (int i = 0; i < _otherDefines.Count; i++)
            if (_otherDefines[i].Lhs.Equals(lhs))
            {
                _otherDefines[i] = (lhs, rhs);
                return;
            }
        _otherDefines.Add((lhs, rhs));
    }

    /// <summary>Applies every active define to <paramref name="clause"/>'s
    /// term, the head included. Semantic choices, Arity's:
    /// <list type="bullet">
    /// <item>A macro matches by unification: <c>define(k(X, X) = same(X))</c>
    /// rewrites <c>k(A, B)</c> to <c>same(A)</c> and makes A and B one
    /// variable in the whole clause.</item>
    /// <item>What a macro gave is looked at again, so with
    /// <c>define(a = b)</c> and <c>define(b = c)</c> active <c>a</c> is
    /// <c>c</c>, and a macro that gives itself back is an error.</item>
    /// <item>Functor names are not renamed: <c>define(f = g)</c> rewrites the
    /// atom <c>f</c>, and <c>f(1)</c> keeps its functor.</item>
    /// <item>Defines do not apply inside another define directive's own
    /// arguments (callers consume defines before calling this).</item>
    /// </list></summary>
    private Clause ApplyDefines(Clause clause)
    {
        clause = SubstituteDefinesIn(clause);
        return _flags.ArityCompat ? ArityCase.Lower(clause) : clause;
    }

    private Clause SubstituteDefinesIn(Clause clause)
    {
        // A condition asks whether a name is defined before the name is
        // replaced by what it stands for.
        Term term = clause.Term;
        if (term is CompoundTerm { Functor: ":-", Args: [CompoundTerm { Functor: "if" or "elif", Args: [var condition] } test] } directive
            && AnswerDefined(condition) is var answered && !ReferenceEquals(answered, condition))
        {
            term = new CompoundTerm(":-", new Term[]
            {
                new CompoundTerm(test.Functor, new[] { answered }) { Position = test.Position },
            }) { Position = directive.Position };
            clause = Clause.From(term);
        }
        if (_atomDefines is null && _macroDefines is null && _otherDefines is null) return clause;
        _defineBindings?.Clear();
        _defineTrail?.Clear();
        _defineRewrites = 0;
        _definePosition = clause.Position;
        Term substituted = ExpandDefines(clause.Term);
        if (_defineBindings is { Count: > 0 }) substituted = WithDefineBindings(substituted);
        // Re-classify: substitution at the clause's top level could in
        // principle change its shape (e.g. an atom clause rewritten to a
        // :-/2 term).
        return ReferenceEquals(substituted, clause.Term)
            ? clause
            : Clause.From(substituted);
    }

    // defined(Name) of a condition, answered from the defines read so far.
    private Term AnswerDefined(Term t)
    {
        if (t is not CompoundTerm c) return t;
        if (c is { Functor: "defined", Args: [var name] })
        {
            bool defined = name switch
            {
                AtomTerm a => _atomDefines?.ContainsKey(a.Name) == true,
                CompoundTerm macro => _macroDefines?.ContainsKey((macro.Functor, macro.Args.Length)) == true,
                _ => _otherDefines?.Exists(d => d.Lhs.Equals(name)) == true,
            };
            return new AtomTerm(defined ? "true" : "fail") { Position = c.Position };
        }
        if (c.Functor is not ("," or ";" or "\\+" or "not")) return t;
        Term[]? args = null;
        for (int i = 0; i < c.Args.Length; i++)
        {
            Term s = AnswerDefined(c.Args[i]);
            if (args is null && !ReferenceEquals(s, c.Args[i])) args = (Term[])c.Args.Clone();
            if (args is not null) args[i] = s;
        }
        return args is null ? t : new CompoundTerm(c.Functor, args) { Position = c.Position };
    }

    // What the macros of one clause bound, by variable name, and the names in
    // the order bound, to undo a unification that fails.
    private Dictionary<string, Term>? _defineBindings;
    private List<string>? _defineTrail;
    private int _defineRewrites, _defineFresh;
    private SourcePosition _definePosition;

    // A macro that gives itself back would be rewritten for ever.
    private const int MostDefineRewrites = 100_000;

    private Term DefineBound(Term t)
    {
        while (t is VarTerm v && _defineBindings is not null
               && _defineBindings.TryGetValue(v.Name, out Term? bound))
            t = bound;
        return t;
    }

    // What stands at this node once the macros have been applied to it, as
    // many times as one applies.
    private Term RewriteByDefines(Term t)
    {
        while (true)
        {
            t = DefineBound(t);
            Term? given = null;
            if (t is AtomTerm a)
            {
                if (_atomDefines is not null && _atomDefines.TryGetValue(a.Name, out Define? atomDefine))
                    given = GivenBy(atomDefine, null);
            }
            else if (t is CompoundTerm c)
            {
                if (_macroDefines is not null
                    && _macroDefines.TryGetValue((c.Functor, c.Args.Length), out Define? macro))
                    given = GivenBy(macro, c);
            }
            else if (_otherDefines is not null && t is not VarTerm)
            {
                foreach (var (lhs, rhs) in _otherDefines)
                    if (lhs.Equals(t)) { given = rhs; break; }
            }
            if (given is null) return t;
            if (++_defineRewrites > MostDefineRewrites)
                throw new ParseException(
                    "define: a macro used in this clause gives itself back, so its expansion has no end.",
                    _definePosition);
            t = given;
        }
    }

    // The last argument is walked in a loop, so a long list costs no depth,
    // and a node whose last argument is no compound allocates nothing.
    private Term ExpandDefines(Term t)
    {
        Term current = RewriteByDefines(t);
        if (current is not CompoundTerm { Args.Length: > 0 } node) return current;
        List<(CompoundTerm Node, Term[]? Args)>? spine = null;
        Term[]? args;
        Term last;
        while (true)
        {
            args = null;
            for (int i = 0; i < node.Args.Length - 1; i++)
            {
                Term s = ExpandDefines(node.Args[i]);
                if (args is null && !ReferenceEquals(s, node.Args[i])) args = (Term[])node.Args.Clone();
                if (args is not null) args[i] = s;
            }
            last = RewriteByDefines(node.Args[^1]);
            if (last is not CompoundTerm { Args.Length: > 0 } next) break;
            (spine ??= new List<(CompoundTerm, Term[]?)>()).Add((node, args));
            node = next;
        }
        Term result = WithLastArgument(node, args, last);
        if (spine is not null)
            for (int k = spine.Count - 1; k >= 0; k--)
                result = WithLastArgument(spine[k].Node, spine[k].Args, result);
        return result;
    }

    private static Term WithLastArgument(CompoundTerm node, Term[]? args, Term last)
    {
        if (!ReferenceEquals(last, node.Args[^1]))
        {
            args ??= (Term[])node.Args.Clone();
            args[^1] = last;
        }
        return args is null ? node : new CompoundTerm(node.Functor, args) { Position = node.Position };
    }

    // The right side of a macro for this use of it, or null when its left
    // side does not unify with the term.
    private Term? GivenBy(Define define, CompoundTerm? used)
    {
        Term lhs = define.Lhs, rhs = define.Rhs;
        if (define.HasVariables)
        {
            var names = new Dictionary<string, VarTerm>(StringComparer.Ordinal);
            int use = ++_defineFresh;
            lhs = WithFreshVariables(lhs, names, use);
            rhs = WithFreshVariables(rhs, names, use);
        }
        if (used is not null)
        {
            int mark = _defineTrail?.Count ?? 0;
            if (!UnifyForDefine(lhs, used))
            {
                for (int i = (_defineTrail?.Count ?? 0) - 1; i >= mark; i--)
                {
                    _defineBindings!.Remove(_defineTrail![i]);
                    _defineTrail.RemoveAt(i);
                }
                return null;
            }
        }
        if (!define.Computed) return rhs;
        // Arity answers err for what it cannot evaluate, here as at run time.
        return TryEvaluateDefine(ExpandDefines(WithDefineBindings(rhs)), out Term? value)
            ? value : new AtomTerm("err");
    }

    private static Term WithFreshVariables(Term t, Dictionary<string, VarTerm> names, int use)
    {
        switch (t)
        {
            case VarTerm { Name: "_" }: return t;
            case VarTerm v:
                if (!names.TryGetValue(v.Name, out VarTerm? fresh))
                    names[v.Name] = fresh = new VarTerm("_Define" + use + "_" + v.Name);
                return fresh;
            case CompoundTerm c:
            {
                var args = new Term[c.Args.Length];
                for (int i = 0; i < args.Length; i++) args[i] = WithFreshVariables(c.Args[i], names, use);
                return new CompoundTerm(c.Functor, args) { Position = c.Position };
            }
            default: return t;
        }
    }

    private bool UnifyForDefine(Term pattern, Term term)
    {
        var pending = new Stack<(Term, Term)>();
        pending.Push((pattern, term));
        while (pending.Count > 0)
        {
            var (x, y) = pending.Pop();
            x = DefineBound(x);
            y = DefineBound(y);
            if (ReferenceEquals(x, y)) continue;
            if (x is VarTerm vx)
            {
                if (vx.Name == "_" || (y is VarTerm same && same.Name == vx.Name)) continue;
                if (!BindForDefine(vx.Name, y)) return false;
                continue;
            }
            if (y is VarTerm vy)
            {
                if (vy.Name != "_" && !BindForDefine(vy.Name, x)) return false;
                continue;
            }
            if (x is CompoundTerm cx)
            {
                if (y is not CompoundTerm cy || cx.Functor != cy.Functor || cx.Args.Length != cy.Args.Length)
                    return false;
                for (int i = 0; i < cx.Args.Length; i++) pending.Push((cx.Args[i], cy.Args[i]));
                continue;
            }
            if (!x.Equals(y)) return false;
        }
        return true;
    }

    // No variable is bound to a term that holds it: the clause stays a tree.
    private bool BindForDefine(string name, Term value)
    {
        var pending = new Stack<Term>();
        pending.Push(value);
        while (pending.Count > 0)
        {
            Term t = DefineBound(pending.Pop());
            if (t is VarTerm v && v.Name == name) return false;
            if (t is CompoundTerm c)
                foreach (Term arg in c.Args) pending.Push(arg);
        }
        (_defineBindings ??= new Dictionary<string, Term>(StringComparer.Ordinal))[name] = value;
        (_defineTrail ??= new List<string>()).Add(name);
        return true;
    }

    // The term with each bound variable replaced by what it is bound to.
    private Term WithDefineBindings(Term t)
    {
        if (_defineBindings is not { Count: > 0 }) return t;
        List<(CompoundTerm Node, Term[]? Args)>? spine = null;
        Term current;
        while (true)
        {
            current = DefineBound(t);
            if (current is not CompoundTerm c || c.Args.Length == 0) break;
            Term[]? args = null;
            for (int i = 0; i < c.Args.Length - 1; i++)
            {
                Term s = WithDefineBindings(c.Args[i]);
                if (args is null && !ReferenceEquals(s, c.Args[i])) args = (Term[])c.Args.Clone();
                if (args is not null) args[i] = s;
            }
            (spine ??= new List<(CompoundTerm, Term[]?)>()).Add((c, args));
            t = c.Args[^1];
        }
        if (spine is null) return current;
        for (int k = spine.Count - 1; k >= 0; k--)
        {
            var (node, args) = spine[k];
            if (!ReferenceEquals(current, node.Args[^1]))
            {
                args ??= (Term[])node.Args.Clone();
                args[^1] = current;
            }
            current = args is null ? node : new CompoundTerm(node.Functor, args) { Position = node.Position };
        }
        return current;
    }

    // An expression of numbers, evaluated as the program's arithmetic is.
    private bool TryEvaluateDefine(Term expression, out Term? value)
    {
        value = null;
        bool arity = _flags.ArityCompat;
        if (!TryEvaluate(expression, arity, out Shumway.Builtins.Number n)) return false;
        if (arity) n = Shumway.Builtins.ArithmeticEvaluator.WholeAsInteger(n);
        if (n.IsRat) return false;
        value = n.IsFloat ? new FloatTerm(n.FloatValue)
            : n.IsBig ? new BigIntTerm(n.BigValue)
            : new IntTerm(n.IntValue);
        return true;
    }

    private static bool TryEvaluate(Term expression, bool arity, out Shumway.Builtins.Number result)
    {
        result = default;
        switch (expression)
        {
            case IntTerm i: result = new Shumway.Builtins.Number(i.Value); return true;
            case BigIntTerm b: result = new Shumway.Builtins.Number(b.Value); return true;
            case FloatTerm f: result = new Shumway.Builtins.Number(f.Value); return true;
            case CompoundTerm c when c.Args.Length == 2
                    && Shumway.Builtins.ArithmeticEvaluator.TryBinOp(c.Functor, arity, out var binary):
                if (!TryEvaluate(c.Args[0], arity, out var left) || !TryEvaluate(c.Args[1], arity, out var right))
                    return false;
                try
                {
                    // The dialect's `/` of two integers is the quotient, a
                    // fraction when there is one.
                    if (arity && binary == Shumway.Builtins.ArithmeticEvaluator.BinOp.Div
                        && !left.IsFloat && !right.IsFloat)
                    {
                        if (right.AsDouble() == 0) return false;
                        result = new Shumway.Builtins.Number(left.AsDouble() / right.AsDouble());
                    }
                    else result = Shumway.Builtins.ArithmeticEvaluator.ApplyBin(binary, left, right);
                    return true;
                }
                catch (Exception) { return false; }
            case CompoundTerm c when c.Args.Length == 1
                    && Shumway.Builtins.ArithmeticEvaluator.TryUnOp(c.Functor, arity, out var unary):
                if (!TryEvaluate(c.Args[0], arity, out var operand)) return false;
                try { result = Shumway.Builtins.ArithmeticEvaluator.ApplyUn(unary, operand); return true; }
                catch (Exception) { return false; }
            default: return false;
        }
    }

    public OperatorTable Operators => _operators;

    /// <summary>Parses every clause in the underlying source and yields them in
    /// order. Returns once the underlying token stream reports EOF.</summary>
    public IEnumerable<Clause> ReadAll()
    {
        while (true)
        {
            if (_parser.IsAtEnd())
            {
                if (LeaveIncludedText()) continue;
                yield break;
            }
            Term term = ReadClauseTermNamingTheFile();
            Clause clause = Clause.From(term);
            bool kept = Including?.Invoke() ?? true;

            // A `:- define(A = B).` directive is consumed
            // here, before substitution — active defines are not applied
            // inside another define directive's own arguments.
            if (kept && clause.Kind == ClauseKind.Directive
                && TryHandleDefineDirective(clause))
                continue;

            clause = ApplyDefines(clause);

            if (clause.Kind == ClauseKind.Directive)
            {
                if (kept) ProcessDirective(clause);
                // An Arity code section is skipped in either branch: its text
                // is not Prolog.
                if (TryHandleAritySectionDirective(clause, out var sectionRepl))
                {
                    // `:- c.` → captured `$native_decls` directive; `:- prolog.` → drop.
                    if (sectionRepl is not null) yield return sectionRepl;
                    continue;
                }
            }

            yield return clause;
        }
    }

    /// <summary>arity_compat only — Arity native-code
    /// sections. <c>:- c.</c> switches the source to embedded C that
    /// must be skipped raw (it isn't parseable as Prolog) until a line
    /// starting with the directive <c>:- prolog.</c> (or EOF, which
    /// ends the module normally); <c>:- prolog.</c> met in normal
    /// Prolog mode is a silent no-op. Returns true when the directive
    /// was consumed here (the caller drops it — it never reaches the
    /// compile/consult directive pass).</summary>
    /// <summary>What a tool says of a <c>:- c.</c> section with no end.</summary>
    public const string UnclosedNativeSection =
        "the C section opened by ':- c.' has no end: the rest of the file is read as C. "
        + "End it with ':- prolog.' or with a line '#prolog'.";

    private bool TryHandleAritySectionDirective(Clause clause, out Clause? replacement)
    {
        replacement = null;
        if (!_flags.ArityCompat) return false;
        if (clause.Term is not CompoundTerm d || d.Args.Length != 1
            || d.Args[0] is not AtomTerm a)
            return false;
        if (a.Name == "c")
        {
            // The lexer takes over the raw character stream; a stale
            // peeked token would replay ahead of the resumed input.
            _parser.DiscardLookahead();
            string declsText = _parser.CurrentLexer.SkipNativeCodeSection(out bool closed);
            // ADR-022 — capture the raw `:- c` declaration
            // text in a synthetic `:- '$native_decls'(RawText)` directive (raw
            // text as a non-interned StringTerm) so a later stage can hand it to
            // the C-subset parser. Until then it is an ignored directive
            // (`$native_decls` is in ShmoCompiler.RecognizedDirectives so no
            // arity_compat warning fires).
            replacement = Clause.From(new CompoundTerm(":-",
                new Term[]
                {
                    // A second argument when the section ran to the end of
                    // the source: who takes the directive says so.
                    new CompoundTerm("$native_decls", closed
                        ? new Term[] { new StringTerm(declsText, Shumway.Core.TextKind.Codes) { Position = clause.Position } }
                        : new Term[]
                        {
                            new StringTerm(declsText, Shumway.Core.TextKind.Codes) { Position = clause.Position },
                            new AtomTerm("unclosed"),
                        })
                        { Position = clause.Position },
                })
                { Position = clause.Position });
            return true;
        }
        return a.Name == "prolog";
    }

    /// <summary>Like <see cref="ReadAll"/> but with C-style error
    /// recovery: a <see cref="ParseException"/> on one clause is
    /// captured as a <see cref="ClauseOrError.Error"/> entry and the
    /// reader resyncs to the next clause-terminator dot before trying
    /// the next clause. Stops yielding once
    /// <paramref name="maxErrors"/> errors have accumulated (default
    /// 100) — preventing a hopelessly malformed file from drowning
    /// the diagnostics stream.</summary>
    public IEnumerable<ClauseOrError> ReadAllCollectingErrors(int maxErrors = 100)
    {
        int errors = 0;
        while (true)
        {
            Clause? parsed = null;
            ClauseOrError? errorEntry = null;
            bool atEnd = false;
            try
            {
                // IsAtEnd peeks the next token, so it too can
                // throw on unlexable input — it must sit inside the
                // recovery try or a bad character right after a clause
                // escapes as a crash.
                if (_parser.IsAtEnd())
                {
                    if (LeaveIncludedText()) continue;
                    atEnd = true;
                }
                else
                {
                    Term term = _parser.ReadClauseTerm();
                    parsed = Clause.From(term);
                    if (parsed.Kind == ClauseKind.Directive)
                    {
                        try
                        {
                            // define directives are consumed
                            // pre-substitution (a malformed one — e.g.
                            // `:- define(x).` without `=` — throws and is
                            // captured as a diagnostic like any other
                            // directive error).
                            if (!(Including?.Invoke() ?? true))
                            {
                                parsed = ApplyDefines(parsed);   // in a skipped branch: no effect
                            }
                            else if (TryHandleDefineDirective(parsed))
                            {
                                parsed = null;   // consumed
                            }
                            else
                            {
                                parsed = ApplyDefines(parsed);
                                ProcessDirective(parsed);
                            }
                        }
                        catch (ParseException dirEx)
                        {
                            // A directive that parsed structurally but
                            // failed in ApplyOpDirective / etc. counts as
                            // an error but the directive clause itself
                            // is discarded.
                            errorEntry = ClauseOrError.Error(dirEx.Message, dirEx.Position, IncludedFile);
                            parsed = null;
                        }
                        if (parsed is not null
                            && TryHandleAritySectionDirective(parsed, out var sectionRepl))
                            // `:- c.` → captured `$native_decls` directive (yielded
                            // below); `:- prolog.` → null (dropped).
                            parsed = sectionRepl;
                    }
                    else
                    {
                        parsed = ApplyDefines(parsed);
                    }
                }
            }
            catch (ParseException ex)
            {
                errorEntry = ClauseOrError.Error(ex.Message, ex.Position, IncludedFile);
                _parser.SkipToClauseTerminator();
            }
            catch (LexerException ex)
            {
                // A tokenizer error (e.g. Arity's backquote
                // char literals — a character Shumway has no lexeme
                // for) is a diagnostic like any parse error, not a
                // crash. SkipToClauseTerminator steps over unlexable
                // characters raw, so the resync always progresses.
                errorEntry = ClauseOrError.Error(ex.Message, ex.Position, IncludedFile);
                _parser.SkipToClauseTerminator();
            }
            catch (Shumway.Core.PrologRuntimeException ex)
                when (ex.Kind == "resource_error")
            {
                // A term nested deeper than the reader can descend
                // (RecursionGuard). Nothing is wrong with the text, so this
                // is not a syntax error — but it is still one clause the
                // reader steps over to get on with the file.
                errorEntry = ClauseOrError.ResourceLimit(ex.Detail, default, IncludedFile);
                _parser.SkipToClauseTerminator();
            }
            if (atEnd) yield break;

            if (errorEntry is not null)
            {
                yield return errorEntry;
                errors++;
                if (errors >= maxErrors)
                {
                    yield return ClauseOrError.Error(
                        $"Too many parse errors ({errors}); stopping.",
                        default);
                    yield break;
                }
                continue;
            }

            if (parsed is not null)
                yield return ClauseOrError.Ok(parsed);
        }
    }

    private void ProcessDirective(Clause clause)
    {
        // The clause's term is :-/1; the actual directive body is its only arg.
        if (clause.Term is not CompoundTerm dCompound || dCompound.Args.Length != 1) return;
        Term body = dCompound.Args[0];

        if (body is CompoundTerm { Functor: "op", Args: var opArgs } && opArgs.Length == 3)
            ApplyOpDirective(opArgs, clause.Position);
        else if (body is CompoundTerm { Functor: "set_prolog_flag", Args: var spfArgs }
                 && spfArgs.Length == 2)
            ApplySetPrologFlagDirective(spfArgs, clause.Position);
        else if (body is CompoundTerm { Functor: "char_conversion", Args: var ccArgs }
                 && ccArgs.Length == 2)
            ApplyCharConversionDirective(ccArgs, clause.Position);
        else if (body is CompoundTerm { Functor: "module", Args: [var modName, var exportList] })
        {
            // ADR-046 — the rest of the file parses with the module's own
            // operator layer; ops in the export list land there too.
            if (ModuleLayerProvider is not null && modName is AtomTerm modAtom)
            {
                _operators = ModuleLayerProvider(modAtom.Name);
                _parser.SwitchOperators(_operators);
            }
            ApplyModuleListOps(exportList, clause.Position);
        }
    }

    /// <summary>SICStus/Scryer allow <c>op(P, T, N)</c> entries in a module's export
    /// list (<c>:- module(atts, [op(1199, fx, attribute), ...])</c>): the operator is
    /// active for the rest of the module's own source and becomes importable. We
    /// activate each here, in place, so the module body parses with them — the same
    /// point a standalone <c>:- op</c> directive would take effect.</summary>
    private void ApplyModuleListOps(Term exportList, SourcePosition pos)
    {
        Term cursor = exportList;
        while (cursor is CompoundTerm { Functor: ".", Args: [var element, var rest] })
        {
            if (element is CompoundTerm { Functor: "op", Args: var opArgs } && opArgs.Length == 3)
                ApplyOpDirective(opArgs, pos);
            cursor = rest;
        }
    }

    /// <summary>ISO §6.4.2 / §8.14.5. The directive
    /// <c>:- char_conversion(In, Out)</c> registers an in-character
    /// to out-character mapping that the lexer applies to the start
    /// of the next token. An identity mapping (<c>In == Out</c>)
    /// removes the entry per ISO. <c>In</c> and <c>Out</c> must be
    /// one-character atoms.</summary>
    private void ApplyCharConversionDirective(Term[] args, SourcePosition pos)
    {
        if (args[0] is not AtomTerm inAtom || inAtom.Name.Length != 1)
            throw new ParseException(
                "char_conversion/2 directive: first argument must be a one-character atom.", pos);
        if (args[1] is not AtomTerm outAtom || outAtom.Name.Length != 1)
            throw new ParseException(
                "char_conversion/2 directive: second argument must be a one-character atom.", pos);
        char inCh = inAtom.Name[0];
        char outCh = outAtom.Name[0];
        if (inCh == outCh)
            _flags.CharConversion.Remove(inCh);
        else
            _flags.CharConversion[inCh] = outCh;
    }

    private void ApplySetPrologFlagDirective(Term[] args, SourcePosition pos)
    {
        // The reader's only business here is the eager parse-time effect of
        // the two flags that gate the lexer/reader itself. Anything it
        // cannot apply -- a variable argument, a wrong value -- is not a
        // syntax error: the directive is a runtime goal that will raise its
        // own ISO error (instantiation_error, domain_error) when it
        // executes, and in a quad transcript the very point of the line may
        // be asserting that error (issue #109: a reader-side rejection
        // aborted the whole consult before the test was even captured).
        if (args[0] is not AtomTerm flagName) return;
        if (args[1] is not AtomTerm valueName) return;
        if (flagName.Name == "double_quotes")
        {
            _flags.DoubleQuotes = valueName.Name switch
            {
                "codes"  => DoubleQuotesMode.Codes,
                "chars"  => DoubleQuotesMode.Chars,
                "atom"   => DoubleQuotesMode.Atom,
                "string" => DoubleQuotesMode.String,
                _ => _flags.DoubleQuotes,   // bogus value: runtime domain_error
            };
        }
        else if (flagName.Name == "arity_compat")
        {
            // Must take effect during lexing (it gates the
            // $...$ atom syntax and #line markers), so flip the live
            // lexer too, like char_conversion does via its shared map.
            if (valueName.Name is not ("true" or "false"))
                return;                     // bogus value: runtime domain_error
            bool on = valueName.Name == "true";
            // The rest of the file reads double-quoted text as the builtin
            // will have it: codes.
            if (on) _flags.TurnOnArityCompat();
            else _flags.ArityCompat = false;
            _parser.CurrentLexer.ArityCompat = on;
            _operators.UseArityOperators(on);
        }
        // Unknown flags are silently ignored at parse time — the
        // runtime builtin raises a domain_error instead, which is
        // where the diagnostic is more useful.
    }

    private void ApplyOpDirective(Term[] args, SourcePosition pos)
    {
        if (args[0] is not IntTerm precTerm)
            throw new ParseException(
                "op/3 directive: first argument (precedence) must be an integer.", pos);
        if (args[1] is not AtomTerm typeTerm)
            throw new ParseException(
                "op/3 directive: second argument (type) must be an atom.", pos);

        int precedence = (int)precTerm.Value;
        OperatorType type = ParseOperatorType(typeTerm.Name, pos);

        // ADR-046 — `op(P, T, user:Name)` (SWI's escape) defines in the
        // root (user/global) table regardless of the module being read;
        // `op(P, T, m:Name)` targets module m's layer. An unqualified name
        // defines in the current layer.
        Term nameSpec = args[2];
        OperatorTable target = _operators;
        if (nameSpec is CompoundTerm { Functor: ":", Args: [AtomTerm qual, var inner] })
        {
            nameSpec = inner;
            if (qual.Name == "user")
            {
                target = _operators;
                while (target.Parent is not null) target = target.Parent;
            }
            else if (ModuleLayerProvider is not null)
            {
                target = ModuleLayerProvider(qual.Name);
            }
        }
        foreach (string name in ExpandNames(nameSpec, pos))
            target.Define(name, precedence, type);
    }

    private static IEnumerable<string> ExpandNames(Term spec, SourcePosition pos)
    {
        // Single atom: the operator's name as-is.
        if (spec is AtomTerm a)
        {
            yield return a.Name;
            yield break;
        }

        // Otherwise a Prolog list of atoms: walk the cons cells.
        Term cursor = spec;
        while (cursor is CompoundTerm { Functor: ".", Args: var consArgs } && consArgs.Length == 2)
        {
            if (consArgs[0] is not AtomTerm element)
                throw new ParseException(
                    "op/3 directive: list elements must be atoms.", pos);
            yield return element.Name;
            cursor = consArgs[1];
        }

        if (cursor is not AtomTerm { Name: "[]" })
            throw new ParseException(
                "op/3 directive: third argument must be an atom or a proper list of atoms.",
                pos);
    }

    private static OperatorType ParseOperatorType(string s, SourcePosition pos) => s switch
    {
        "fx" => OperatorType.Fx,
        "fy" => OperatorType.Fy,
        "xf" => OperatorType.Xf,
        "yf" => OperatorType.Yf,
        "xfx" => OperatorType.Xfx,
        "xfy" => OperatorType.Xfy,
        "yfx" => OperatorType.Yfx,
        _ => throw new ParseException(
            $"op/3 directive: unknown operator type '{s}' "
            + "(expected one of fx, fy, xf, yf, xfx, xfy, yfx).", pos),
    };
}
