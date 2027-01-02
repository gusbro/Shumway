namespace Shumway.Builtins;

/// <summary>
/// Bootstrap for the standard Shumway builtins. <see cref="EnsureRegistered"/>
/// is idempotent — repeated calls have no effect after the first — so callers
/// (typically the <c>PrologEngine</c> constructor) can invoke it unconditionally
/// without worrying about double-registration. Builtins themselves are
/// registered through <see cref="BuiltinsRegistry"/>, which deduplicates by
/// functor.
/// </summary>
public static class StandardBuiltins
{
    private static int _initialized;

    public static void EnsureRegistered()
    {
        // Cheap lock-free guard on the way in; the flag goes up on the way
        // out. Claiming it first (Interlocked.Exchange) let a second caller
        // through while the registry was still half-populated — it saw
        // "already done" and then could not find a builtin the first caller
        // had not reached yet. Every caller now either does the work or waits.
        if (System.Threading.Volatile.Read(ref _initialized) != 0) return;
        lock (_initLock)
        {
            if (_initialized != 0) return;
            RegisterAll();
            System.Threading.Volatile.Write(ref _initialized, 1);
        }
    }

    private static readonly object _initLock = new();

    private static void RegisterAll()
    {

        // CLP(FD) native bound + domain primitives — the clpfd library
        // calls these.
        FdBoundBuiltins.Register();
        ClpfdDomainBuiltins.Register();

        const string Cmp = "Unification & comparison";
        BuiltinsRegistry.Register("=",   2, UnifyBuiltins.Unify,
            Cmp, "=(?Term1, ?Term2)", "Unifies the two terms.", kind: PredicateKind.Iso);
        // \=/2 itself is a prelude wrapper over this three-state core: the
        // trial-only builtin cannot run attvar hooks (freeze must fire, dif
        // may veto), so an attvar-touching trial defers to \+ X = Y there.
        BuiltinsRegistry.Register("$not_unifiable3", 3, UnifyBuiltins.NotUnifiable3,
            Cmp, "'$not_unifiable3'(?Term1, ?Term2, -Verdict)",
            "Trial-unification verdict behind \\=/2: t (cannot unify), f (unifies), "
            + "m (bound an attributed variable - the wrapper must re-decide with hooks).");
        BuiltinsRegistry.Register("==",  2, UnifyBuiltins.StructurallyEqual,
            Cmp, "==(@Term1, @Term2)", "Succeeds if the two terms are structurally identical.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("\\==",2, UnifyBuiltins.StructurallyNotEqual,
            Cmp, "\\==(@Term1, @Term2)", "Succeeds if the two terms are not structurally identical.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("unify_with_occurs_check", 2,
            UnifyBuiltins.UnifyWithOccursCheck,
            Cmp, "unify_with_occurs_check(?Term1, ?Term2)",
            "Like =/2 but fails when a variable would be bound to a term containing that same variable, so it never builds a cyclic term. Not affected by the occurs_check flag, which applies the same check to ordinary unification.", kind: PredicateKind.Iso);

        // Arithmetic.
        const string Arith = "Arithmetic";
        BuiltinsRegistry.Register("is",  2, ArithmeticBuiltins.Is,
            Arith, "is(?Result, +Expr)", "Evaluates the arithmetic expression on the right and unifies it with the left.", kind: PredicateKind.Iso);
        // ADR-018 — `X is A op B` and the comparisons compile to the a_eval_*
        // instruction set, so the old internal `$arith2`/`$arith1` rewrite
        // builtins are gone; the `is`/`=:=`/... builtins above remain for the
        // runtime meta-call path (e.g. `call(X is Y)`).
        BuiltinsRegistry.Register("=:=", 2, ArithmeticBuiltins.ArithEqual,
            Arith, "=:=(+Expr1, +Expr2)", "Succeeds if the two arithmetic expressions are equal.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("=\\=",2, ArithmeticBuiltins.ArithNotEqual,
            Arith, "=\\=(+Expr1, +Expr2)", "Succeeds if the two arithmetic expressions are unequal.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("<",   2, ArithmeticBuiltins.ArithLess,
            Arith, "<(+Expr1, +Expr2)", "Arithmetic less-than comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register(">",   2, ArithmeticBuiltins.ArithGreater,
            Arith, ">(+Expr1, +Expr2)", "Arithmetic greater-than comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("=<",  2, ArithmeticBuiltins.ArithLessOrEqual,
            Arith, "=<(+Expr1, +Expr2)", "Arithmetic less-than-or-equal comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register(">=",  2, ArithmeticBuiltins.ArithGreaterOrEqual,
            Arith, ">=(+Expr1, +Expr2)", "Arithmetic greater-than-or-equal comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("between", 3, ArithmeticBuiltins.Between,
            Arith, "between(+Low, +High, ?X)", "Succeeds when X is in the inclusive integer range; enumerates it when unbound.");
        BuiltinsRegistry.Register("succ",    2, ArithmeticBuiltins.Succ,
            Arith, "succ(?Int1, ?Int2)", "Relates a non-negative integer to its successor, in either direction.");
        BuiltinsRegistry.Register("plus",    3, ArithmeticBuiltins.Plus,
            Arith, "plus(?Int1, ?Int2, ?Sum)", "Relates Int1 + Int2 = Sum, solving for whichever single argument is unbound.");

        // Type tests.
        const string Types = "Type checking";
        BuiltinsRegistry.Register("var",     1, TypeBuiltins.IsVar,
            Types, "var(@Term)", "Succeeds if the argument is an unbound variable.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("nonvar",  1, TypeBuiltins.IsNonVar,
            Types, "nonvar(@Term)", "Succeeds if the argument is not an unbound variable.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atom",    1, TypeBuiltins.IsAtom,
            Types, "atom(@Term)", "Succeeds if the argument is an atom.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("integer", 1, TypeBuiltins.IsInteger,
            Types, "integer(@Term)", "Succeeds if the argument is an integer.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("float",   1, TypeBuiltins.IsFloat,
            Types, "float(@Term)", "Succeeds if the argument is a float.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("rational", 1, TypeBuiltins.IsRational,
            Types, "rational(@Term)", "Succeeds if the argument is a rational number (an integer is a rational with denominator 1).");
        BuiltinsRegistry.Register("number",  1, TypeBuiltins.IsNumber,
            Types, "number(@Term)", "Succeeds if the argument is a number.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atomic",  1, TypeBuiltins.IsAtomic,
            Types, "atomic(@Term)", "Succeeds if the argument is atomic (atom, number or string).", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("compound",1, TypeBuiltins.IsCompound,
            Types, "compound(@Term)", "Succeeds if the argument is a compound term.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("callable",1, TypeBuiltins.IsCallable,
            Types, "callable(@Term)", "Succeeds if the argument is an atom or a compound term.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("is_list", 1, TypeBuiltins.IsList,
            Types, "is_list(@Term)", "Succeeds if the argument is a proper list.");
        BuiltinsRegistry.Register("string", 1, TypeBuiltins.IsString,
            Types, "string(@Term)",
            "Succeeds if the argument is a non-empty proper list of characters or of codes "
            + "(this engine has no separate string type).");
        // Scryer internal fast-path predicate (library error/iso_ext/crypto/…).
        BuiltinsRegistry.Register("$is_partial_string", 1, TypeBuiltins.IsPartialString);
        BuiltinsRegistry.Register("ground",  1, TypeBuiltins.IsGround,
            Types, "ground(@Term)", "Succeeds if the argument contains no unbound variables.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("acyclic_term", 1, TypeBuiltins.AcyclicTerm,
            Types, "acyclic_term(@Term)", "Succeeds if the argument is a finite (acyclic) term.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("cyclic_term", 1, TypeBuiltins.CyclicTerm,
            Types, "cyclic_term(@Term)", "Succeeds if the argument is a cyclic (infinite/rational) term.");
        // SWI kernel type-check internals (library(error)'s has_type/2 uses them).
        BuiltinsRegistry.Register("$is_char", 1, TypeBuiltins.IsCharAtom);
        BuiltinsRegistry.Register("$is_char_code", 1, TypeBuiltins.IsCharCode);
        BuiltinsRegistry.Register("$is_char_list", 2, TypeBuiltins.IsCharList);
        BuiltinsRegistry.Register("$is_code_list", 2, TypeBuiltins.IsCodeList);
        // SWI shim helper (public sub_atom_icasechk/3 lives in the swi shim).
        BuiltinsRegistry.Register("$sub_atom_icasechk", 3, AtomCharBuiltins.SubAtomICaseChk);
        // SWI internal robust list-length primitive (system predicate).
        BuiltinsRegistry.Register("$skip_list", 3, TypeBuiltins.SkipList);
        BuiltinsRegistry.Register("attvar",  1, TypeBuiltins.IsAttVar,
            Types, "attvar(@Term)", "Succeeds if the argument is an attributed variable.");

        // Attributed variables.
        const string Attr = "Attributed variables";
        BuiltinsRegistry.Register("put_attr", 3, AttvarBuiltins.PutAttr,
            Attr, "put_attr(+Var, +Module, +Value)", "Attaches (or replaces) a module's attribute on a variable: the SWI form, "
            + "one value per module.");
        BuiltinsRegistry.Register("$lazy_freeze", 2, AttvarBuiltins.LazyFreeze,
            Attr, "'$lazy_freeze'(-Var, :Goal)", "Internal: delays Goal on Var via the native '$lazy' attribute module.");
        BuiltinsRegistry.Register("get_attr", 3, AttvarBuiltins.GetAttr,
            Attr, "get_attr(+Var, +Module, -Value)", "Reads a module's attribute from a variable, the value put_attr/3 stored.");
        BuiltinsRegistry.Register("del_attr", 2, AttvarBuiltins.DelAttr,
            Attr, "del_attr(+Var, +Module)", "Removes a module's attribute from a variable.");
        BuiltinsRegistry.Register("$attr_modules", 2, AttvarBuiltins.AttrModules,
            Attr, "'$attr_modules'(+Var, -Modules)",
            "The module atoms under which Var carries an attribute (SICStus/Scryer "
            + "library(atts) compatibility primitive).");
        // library(atts) list primitives — the native replacements for the
        // prelude's Prolog walks (the hottest predicates of a clpz solve).
        BuiltinsRegistry.Register("$put_to_attr_list", 3, AttvarBuiltins.PutToAttrList);
        BuiltinsRegistry.Register("$get_from_attr_list", 3, AttvarBuiltins.GetFromAttrList);
        BuiltinsRegistry.Register("$del_from_attr_list", 3, AttvarBuiltins.DelFromAttrList);

        // I/O.
        const string Io = "Input / output";
        BuiltinsRegistry.Register("write",      1, IOBuiltins.Write,
            Io, "write(+Term)", "Writes a term to the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("nl",         0, IOBuiltins.Nl,
            Io, "nl", "Writes a newline to the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("writeln",    1, IOBuiltins.Writeln,
            Io, "writeln(+Term)", "Writes a term followed by a newline.");
        BuiltinsRegistry.Register("write_term",      2, IOBuiltins.WriteTerm,
            Io, "write_term(+Term, +Options)", "Writes a term honouring the given list of write options.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("format",          2, IOBuiltins.Format,
            Io, "format(+Format, +Arguments)", "Writes formatted output from a control string and an argument list.");
        BuiltinsRegistry.Register("write_canonical", 1, IOBuiltins.WriteCanonical,
            Io, "write_canonical(+Term)", "Writes a term in a quoted, operator-free form that reads back.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("write_canonical", 2, IOBuiltins.WriteCanonical2,
            Io, "write_canonical(+Stream, +Term)", "Writes a term in canonical form to a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("write_term",      3, IOBuiltins.WriteTerm3,
            Io, "write_term(+Stream, +Term, +Options)", "Writes a term to a stream honouring options.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("$display", 1, IOBuiltins.Display1);
        BuiltinsRegistry.Register("$display", 2, IOBuiltins.Display2);
        BuiltinsRegistry.Register("writeq",          1, IOBuiltins.Writeq1,
            Io, "writeq(+Term)", "Writes a term in quoted (parseable) form.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("writeq",          2, IOBuiltins.Writeq2,
            Io, "writeq(+Stream, +Term)", "Writes a term in quoted (parseable) form to a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("print",           1, IOBuiltins.Print,
            Io, "print(+Term)", "Writes a term using print conventions.");
        BuiltinsRegistry.Register("print",           2, IOBuiltins.Print2,
            Io, "print(+Stream, +Term)", "Writes a term to a stream using print conventions.");

        // Streams: write + read modes; format/3 stream-aware.
        BuiltinsRegistry.Register("open",      3, StreamBuiltins.Open,
            Io, "open(+File, +Mode, -Stream)", "Opens a file as a stream handle.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("open",      4, StreamBuiltins.OpenWithOptions,
            Io, "open(+File, +Mode, -Stream, +Options)",
            "Opens a file with options (alias, type, encoding, bom, eof_action).",
            kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("close",     1, StreamBuiltins.Close,
            Io, "close(+Stream)", "Closes an open stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("close",     2, StreamBuiltins.Close2,
            Io, "close(+Stream, +Options)",
            "Closes an open stream. Options list (force(Bool), timeout) is parsed "
            + "shallowly: force(true) suppresses close-time exceptions.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("write",     2, StreamBuiltins.WriteToStream,
            Io, "write(+Stream, +Term)", "Writes a term to the given stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("nl",        1, StreamBuiltins.NlOnStream,
            Io, "nl(+Stream)", "Writes a newline to the given stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("$lazy_window", 6, StreamBuiltins.LazyWindow);
        BuiltinsRegistry.Register("partial_string", 3, StreamBuiltins.PartialString,
            Io, "partial_string(+Text, ?Ls, ?Ls0)",
            "Ls is the packed list of Text's characters with Ls0 as its tail.");
        BuiltinsRegistry.Register("get_char",  2, StreamBuiltins.GetChar,
            Io, "get_char(+Stream, -Char)", "Reads and consumes one character from a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("peek_char", 2, StreamBuiltins.PeekChar,
            Io, "peek_char(+Stream, -Char)", "Peeks the next character of a stream without consuming it.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_char",  1, StreamBuiltins.GetChar0,
            Io, "get_char(-Char)", "Reads one character from the current input stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("peek_char", 1, StreamBuiltins.PeekChar0,
            Io, "peek_char(-Char)", "Peeks one character from the current input stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_char",  1, StreamBuiltins.PutChar1,
            Io, "put_char(+Char)", "Writes a single-character atom to the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_char",  2, StreamBuiltins.PutChar2,
            Io, "put_char(+Stream, +Char)", "Writes a single-character atom to the given stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_code",  1, StreamBuiltins.GetCode0,
            Io, "get_code(-Code)", "Reads one character code from the current input stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_code",  2, StreamBuiltins.GetCode2,
            Io, "get_code(+Stream, -Code)", "Reads one character code from a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_unbuffered_char", 1, StreamBuiltins.GetUnbufferedChar,
            Io, "get_unbuffered_char(-Char)",
            "Reads one character from the current input stream.");
        BuiltinsRegistry.Register("get_unbuffered_code", 1, StreamBuiltins.GetUnbufferedCode,
            Io, "get_unbuffered_code(-Code)",
            "Reads one character code from the current input stream.");
        BuiltinsRegistry.Register("peek_code", 1, StreamBuiltins.PeekCode0,
            Io, "peek_code(-Code)", "Peeks one character code from current input.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("peek_code", 2, StreamBuiltins.PeekCode2,
            Io, "peek_code(+Stream, -Code)", "Peeks one character code from a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_code",  1, StreamBuiltins.PutCode1,
            Io, "put_code(+Code)", "Writes the character for Code to the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_code",  2, StreamBuiltins.PutCode2,
            Io, "put_code(+Stream, +Code)", "Writes the character for Code to a stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_byte",  1, StreamBuiltins.GetByte0,
            Io, "get_byte(-Byte)", "Reads one byte from the current input binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("get_byte",  2, StreamBuiltins.GetByte2,
            Io, "get_byte(+Stream, -Byte)", "Reads one byte from a binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("peek_byte", 1, StreamBuiltins.PeekByte0,
            Io, "peek_byte(-Byte)", "Peeks one byte from the current input binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("peek_byte", 2, StreamBuiltins.PeekByte2,
            Io, "peek_byte(+Stream, -Byte)", "Peeks one byte from a binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_byte",  1, StreamBuiltins.PutByte1,
            Io, "put_byte(+Byte)", "Writes one byte to the current output binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("put_byte",  2, StreamBuiltins.PutByte2,
            Io, "put_byte(+Stream, +Byte)", "Writes one byte to a binary stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("current_input",  1, StreamBuiltins.CurrentInput,
            Io, "current_input(-Stream)", "Unifies Stream with a designator for the current input stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("current_output", 1, StreamBuiltins.CurrentOutput,
            Io, "current_output(-Stream)", "Unifies Stream with a designator for the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("set_input",  1, StreamBuiltins.SetInput,
            Io, "set_input(+Stream)", "Sets the current input stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("set_output", 1, StreamBuiltins.SetOutput,
            Io, "set_output(+Stream)", "Sets the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("set_stream", 2, StreamBuiltins.SetStream,
            Io, "set_stream(+Stream, +Property)", "Sets a property of an open stream: alias(A) or eof_action(Action).");
        BuiltinsRegistry.Register("flush_output",   0, StreamBuiltins.FlushOutput0,
            Io, "flush_output", "Flushes the current output stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("flush_output",   1, StreamBuiltins.FlushOutput1,
            Io, "flush_output(+Stream)", "Flushes the given stream.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("at_end_of_stream", 0, StreamBuiltins.AtEndOfStream0,
            Io, "at_end_of_stream", "Succeeds if the current input stream is at end of file.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("at_end_of_stream", 1, StreamBuiltins.AtEndOfStream1,
            Io, "at_end_of_stream(+Stream)", "Succeeds if the given stream is at end of file.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("format",    3, IOBuiltins.Format3,
            Io, "format(+Stream, +Format, +Arguments)", "Writes formatted output to the given stream.");

        // Atom / list manipulation.
        // length/2 and sub_atom/5 live in the prelude so they get full
        // multi-mode semantics — length(L, N) with both args free
        // enumerates 0, 1, 2, …, and sub_atom/5 backtracks through every
        // (Before, Length, After, Sub) decomposition. The C# logic
        // survives as the enumerating $-helpers below.
        const string Lists = "Lists";
        const string Strings = "Atoms & strings";
        BuiltinsRegistry.Register("append",       3, AtomListBuiltins.Append,
            Lists, "append(?List1, ?List2, ?List)", "Concatenates List1 and List2 into List; backtracks over splits of List. A cyclic List1 raises resource_error(finite_memory).", kind: PredicateKind.Library);
        BuiltinsRegistry.Register("atom_codes",   2, AtomListBuiltins.AtomCodes,
            Strings, "atom_codes(?Atom, ?Codes)", "Converts between an atom and its list of character codes.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atom_concat",  3, AtomListBuiltins.AtomConcat,
            Strings, "atom_concat(?Atom1, ?Atom2, ?Atom)", "Concatenates Atom1 and Atom2 into Atom; backtracks over splits of Atom.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atom_length",  2, AtomCharBuiltins.AtomLength,
            Strings, "atom_length(+Atom, ?Length)", "Relates an atom to its length in characters.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atom_chars",   2, AtomCharBuiltins.AtomChars,
            Strings, "atom_chars(?Atom, ?Chars)", "Converts between an atom and its list of one-character atoms.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("char_code",    2, AtomCharBuiltins.CharCode,
            Strings, "char_code(?Char, ?Code)", "Relates a one-character atom to its character code.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("number_codes", 2, AtomCharBuiltins.NumberCodes,
            Strings, "number_codes(?Number, ?Codes)", "Converts between a number and its list of character codes.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("number_chars", 2, AtomCharBuiltins.NumberChars,
            Strings, "number_chars(?Number, ?Chars)", "Converts between a number and its list of one-character atoms.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("atom_string",  2, AtomCharBuiltins.AtomString,
            Strings, "atom_string(?Atom, ?String)", "Converts between an atom and a string.");
        BuiltinsRegistry.Register("atom_number",  2, AtomCharBuiltins.AtomNumber,
            Strings, "atom_number(?Atom, ?Number)", "Converts between an atom and the number it denotes; fails if the atom is not numeric.");
        BuiltinsRegistry.Register("number_string",2, AtomCharBuiltins.NumberString,
            Strings, "number_string(?Number, ?String)", "Converts between a number and its string representation; fails if the string is not numeric.");
        BuiltinsRegistry.Register("unicode_property", 2, AtomCharBuiltins.UnicodeProperty,
            Strings, "unicode_property(+Code, ?Property)",
            "Unicode properties of the character with code Code. "
            + "Property is category(Category) with Category the two-letter Unicode general "
            + "category ('Lu', 'Nd', 'Zs', ...), exact per the .NET Unicode tables.");

        BuiltinsRegistry.Register("$ctype", 4, AtomCharBuiltins.CodeCtype,
            Strings, "'$ctype'(+Code, ?Category, ?Upper, ?Lower)",
            "Unicode general category and simple case mappings of a character code - the classification char_type/2 is built on.");

        // Multi-solution helpers called from the prelude.
        BuiltinsRegistry.Register("$list_length",              2, MultiSolutionHelpers.ListLength);
        BuiltinsRegistry.Register("$cyclic_spine",             1, MultiSolutionHelpers.CyclicSpine);
        BuiltinsRegistry.Register("$make_var_list",            2, MultiSolutionHelpers.MakeVarList);
        BuiltinsRegistry.Register("$type_error_callable",      1, ControlBuiltins.TypeErrorCallable);
        BuiltinsRegistry.Register("$is_evaluable",             2, ControlBuiltins.IsEvaluable);
        BuiltinsRegistry.Register("$sub_atom_decompositions",  2, MultiSolutionHelpers.SubAtomDecompositions);
        BuiltinsRegistry.Register("$sub_atom_enum",            5, MultiSolutionHelpers.SubAtomEnum);
        BuiltinsRegistry.Register("$alc_join",                 3, AtomListBuiltins.AlcJoin);
        BuiltinsRegistry.Register("$alc_split",                3, AtomListBuiltins.AlcSplit);
        // Branch-cut barrier capture (MetaTransform cut transparency).
        BuiltinsRegistry.Register("$get_cut_barrier",          1, MultiSolutionHelpers.GetCutBarrier);
        // The wasm tier's retry/trust asks for this when its choice point's
        // extra trail is above the live top: only the host can unwind it.
        BuiltinsRegistry.Register("$unwind_cp_trails",         0, static engine =>
        {
            engine.UnwindTrailsToChoicePoint();
            return true;
        });
        // ADR-037 — soft-cut commit for a non-inline-eligible ( Cond *-> Then ; Else ).
        BuiltinsRegistry.Register("$soft_cut",                 1, MultiSolutionHelpers.SoftCut1);
        // Arity embedded native goal placeholder (ADR-022). The parser emits
        // '$native_goal'(RawCText) for a `{ ... }` block; consult-time
        // NativeTransform rewrites every occurrence to a real '$native_run'
        // call. A '$native_goal' that survives to run means the source was
        // consulted through a path without native-block support (or {…} was
        // constructed at runtime) — silently succeeding would swallow the
        // block's entire effect, so it is a loud error.
        BuiltinsRegistry.Register("$native_goal",              1, static engine =>
            throw new Shumway.Core.PrologRuntimeException(
                "system_error",
                "embedded native block was not compiled: '$native_goal'/1 reached "
                + "execution. The consult path did not run the native-block transform "
                + "(or the {...} goal was constructed at runtime, which is not supported)."));

        // String-oriented builtins.
        BuiltinsRegistry.Register("string_length", 2, StringBuiltins.StringLength,
            Strings, "string_length(+String, ?Length)", "Relates a string to its length in characters.");
        BuiltinsRegistry.Register("string_concat", 3, StringBuiltins.StringConcat,
            Strings, "string_concat(?String1, ?String2, ?String)", "Concatenates String1 and String2 into String.");
        BuiltinsRegistry.Register("string_chars",  2, StringBuiltins.StringChars,
            Strings, "string_chars(?String, ?Chars)", "Converts between a string and its list of one-character atoms.");
        BuiltinsRegistry.Register("string_codes",  2, StringBuiltins.StringCodes,
            Strings, "string_codes(?String, ?Codes)", "Converts between a string and its list of character codes.");
        BuiltinsRegistry.Register("split_string",  4, StringBuiltins.SplitString,
            Strings, "split_string(+String, +SepChars, +PadChars, -SubStrings)", "Splits a string on separator characters, trimming pad characters.");
        BuiltinsRegistry.Register("upcase_atom",   2, StringBuiltins.UpcaseAtom,
            Strings, "upcase_atom(+Atom, -Upper)", "Relates an atom to its upper-cased form.");
        BuiltinsRegistry.Register("downcase_atom", 2, StringBuiltins.DowncaseAtom,
            Strings, "downcase_atom(+Atom, -Lower)", "Relates an atom to its lower-cased form.");

        // Standard order of terms.
        const string Order = "Term ordering";
        BuiltinsRegistry.Register("compare", 3, StandardOrderBuiltins.Compare3,
            Order, "compare(?Order, @Term1, @Term2)", "Unifies Order with the relation (<, = or >) between the two terms.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("@<",      2, StandardOrderBuiltins.TermLess,
            Order, "@<(@Term1, @Term2)", "Standard-order-of-terms less-than comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("@>",      2, StandardOrderBuiltins.TermGreater,
            Order, "@>(@Term1, @Term2)", "Standard-order-of-terms greater-than comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("@=<",     2, StandardOrderBuiltins.TermLessOrEqual,
            Order, "@=<(@Term1, @Term2)", "Standard-order-of-terms less-than-or-equal comparison.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("@>=",     2, StandardOrderBuiltins.TermGreaterOrEqual,
            Order, "@>=(@Term1, @Term2)", "Standard-order-of-terms greater-than-or-equal comparison.", kind: PredicateKind.Iso);

        // Sorting.
        BuiltinsRegistry.Register("sort",  2, SortBuiltins.Sort,
            Lists, "sort(+List, -Sorted)", "Sorts a list into standard order, removing duplicates.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("msort", 2, SortBuiltins.Msort,
            Lists, "msort(+List, -Sorted)", "Sorts a list into standard order, keeping duplicates.");
        BuiltinsRegistry.Register("keysort", 2, SortBuiltins.Keysort,
            Lists, "keysort(+Pairs, -Sorted)",
            "Stable-sort a list of K-V pairs by K in the standard order of terms. "
            + "Each element must be a -/2 compound; relative order of equal-key "
            + "pairs is preserved.", kind: PredicateKind.Iso);

        // Control.
        const string Control = "Control";
        BuiltinsRegistry.Register("fail", 0, ControlBuiltins.Fail,
            Control, "fail", "Always fails.", kind: PredicateKind.Control);
        BuiltinsRegistry.Register("true", 0, ControlBuiltins.True,
            Control, "true", "Always succeeds.", kind: PredicateKind.Control);
        BuiltinsRegistry.Register("abort", 0, ControlBuiltins.Abort0,
            Control, "abort", "Stops the running query. catch/3 cannot catch it, but setup_call_cleanup/3 cleanups still run.");
        BuiltinsRegistry.Register("halt", 0, ControlBuiltins.Halt0,
            Control, "halt", "Halts the engine with exit code 0.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("halt", 1, ControlBuiltins.Halt1,
            Control, "halt(+Status)", "Halts the engine with the given exit code.", kind: PredicateKind.Iso);
        BuiltinsRegistry.Register("jit_compile", 1, ControlBuiltins.JitCompile,
            Control, "jit_compile(+Mode)",
            "Sets Tier-1 promotion for the goals that follow: off returns the engine to the interpreter, all promotes each predicate on its first call, and a positive integer is the call threshold. cps and nocps choose the form Tier-1 compiles to (continuation code, or the default). Fails if the build cannot set the mode asked for.");
        BuiltinsRegistry.Register("get_cpu_time", 1, ControlBuiltins.GetCpuTime,
            Control, "get_cpu_time(-Time)", "Binds Time to a high-resolution monotonic process timer, in milliseconds (float).");
        // time/1 support (the predicate itself is a prelude meta-predicate).
        BuiltinsRegistry.Register("$time_start", 1, ControlBuiltins.TimeStart);
        BuiltinsRegistry.Register("$time_report", 1, ControlBuiltins.TimeReport);

        // List manipulation extras. member/2 is intentionally not here —
        // it lives in the Prolog prelude so it enumerates solutions via
        // standard backtracking rather than being a one-shot
        // first-solution builtin; ListBuiltins.Member is unreachable from
        // Prolog source.
        BuiltinsRegistry.Register("nth0",         3, ListBuiltins.Nth0,
            Lists, "nth0(?Index, ?List, ?Elem)", "Relates a 0-based index to the list element at that position.", kind: PredicateKind.Library);
        BuiltinsRegistry.Register("nth1",         3, ListBuiltins.Nth1,
            Lists, "nth1(?Index, ?List, ?Elem)", "Relates a 1-based index to the list element at that position.", kind: PredicateKind.Library);
        // The steps of nth0/nth1 and append/3 past an attributed tail, entered
        // by the wake driver (docs/design/builtin-continues-after-wakeups.md).
        BuiltinsRegistry.Register("$nth_gen",     5, ListBuiltins.NthGen);
        BuiltinsRegistry.Register("$append_gen",  3, AtomListBuiltins.AppendGen);
        BuiltinsRegistry.Register("reverse",      2, ListBuiltins.Reverse,
            Lists, "reverse(?List, ?Reversed)", "Relates a list to its reverse. A cyclic list raises resource_error(finite_memory).", kind: PredicateKind.Library);
        BuiltinsRegistry.Register("last",         2, ListBuiltins.Last,
            Lists, "last(?List, ?Last)", "Relates a list to its last element. A cyclic list raises resource_error(finite_memory).", kind: PredicateKind.Library);
        BuiltinsRegistry.Register("list_to_set",  2, ListBuiltins.ListToSet,
            Lists, "list_to_set(+List, -Set)", "Removes duplicates from a list, keeping the first occurrence of each. A cyclic list gives the set of its distinct elements.", kind: PredicateKind.Library);
    }
}
