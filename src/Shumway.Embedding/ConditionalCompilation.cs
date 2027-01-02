using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>What a condition of <see cref="ConditionalCompilation"/> may ask of
/// the program being read, beyond the builtins and the engine's own libraries:
/// <paramref name="Flags"/> as they stand at the directive;
/// <paramref name="PredicateKnown"/> for a name and arity the program defines
/// or declares above the directive (or loaded before), <paramref name="Prelude"/>
/// for one of the prelude, <paramref name="Dynamic"/> and
/// <paramref name="Multifile"/> for one declared so; and
/// <paramref name="LibraryKnown"/> and <paramref name="FileExists"/> for an
/// <c>exists_source/1</c>. <paramref name="Unsupported"/> reports a condition
/// it cannot answer, taken as false; with <paramref name="RunsUnknown"/> such a
/// condition is left to the reader to run as a goal instead (a load does,
/// file-at-a-time compilation cannot).</summary>
internal sealed record ConditionContext(
    PrologFlags Flags,
    Func<string, int, bool> PredicateKnown,
    Func<string, int, bool> Prelude,
    Func<string, int, bool> Dynamic,
    Func<string, int, bool> Multifile,
    Func<string, bool> LibraryKnown,
    Func<string, bool> FileExists,
    Action<Term> Unsupported,
    bool RunsUnknown = false);

/// <summary>Conditional compilation, <c>:- if(Cond)</c>, <c>:- elif(Cond)</c>,
/// <c>:- else</c> and <c>:- endif</c>, for the consult and for file-at-a-time
/// compilation alike, so both keep the same clauses of a source. A clause in
/// an inactive branch is dropped. The forms programs use (<see cref="Holds"/>)
/// are answered without running the program, from what is above the directive,
/// the same in both. Any other a load runs as a goal (<see cref="Pending"/>);
/// file-at-a-time compilation reports it and takes it as false.</summary>
internal sealed class ConditionalCompilation
{
    // One frame per open if: whether its branch is active, and whether a
    // branch of it was taken. A frame is active only when its parent is.
    private readonly List<(bool Active, bool AnyTaken)> _frames = new();
    private readonly ConditionContext _context;
    // An if or elif whose condition waits for the reader to run it.
    private bool _pendingIsElif;

    internal ConditionalCompilation(ConditionContext context) => _context = context;

    /// <summary>Whether the text being read is in an active branch.</summary>
    internal bool Including => _frames.Count == 0 || _frames[^1].Active;

    private bool OuterActive => _frames.Count <= 1 || _frames[^2].Active;

    /// <summary>The condition of the last <c>if</c> or <c>elif</c> consumed,
    /// when it is one only a goal answers; null otherwise. The reader runs it
    /// and gives the answer to <see cref="Resolve"/> before it reads on.</summary>
    internal Term? Pending { get; private set; }

    /// <summary>Takes an <c>if</c>, <c>elif</c>, <c>else</c> or <c>endif</c>
    /// directive body and answers true; answers false for any other. A
    /// condition is evaluated only where its branch could be taken.</summary>
    internal bool TryConsume(Term body)
    {
        Unmatched = null;
        switch (body)
        {
            case CompoundTerm { Functor: "if", Args: [var condition] }:
            {
                if (!Including) { _frames.Add((false, false)); return true; }
                if (Answer(condition) is not bool on) { Defer(condition, elif: false); return true; }
                _frames.Add((on, on));
                return true;
            }
            case CompoundTerm { Functor: "elif", Args: [var condition] }:
            {
                if (_frames.Count <= IncludeFloor) { Unmatched = "elif"; return true; }
                var top = _frames[^1];
                if (!OuterActive || top.AnyTaken) { _frames[^1] = (false, top.AnyTaken); return true; }
                if (Answer(condition) is not bool on) { Defer(condition, elif: true); return true; }
                _frames[^1] = (on, top.AnyTaken || on);
                return true;
            }
            case AtomTerm { Name: "else" }:
            {
                if (_frames.Count <= IncludeFloor) { Unmatched = "else"; return true; }
                var top = _frames[^1];
                _frames[^1] = (OuterActive && !top.AnyTaken, true);
                return true;
            }
            case AtomTerm { Name: "endif" }:
                if (_frames.Count <= IncludeFloor) { Unmatched = "endif"; return true; }
                _frames.RemoveAt(_frames.Count - 1);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The <c>elif</c>, <c>else</c> or <c>endif</c> the last
    /// <see cref="TryConsume"/> took with no <c>if</c> open in its file; null
    /// otherwise. The directive changed nothing.</summary>
    internal string? Unmatched { get; private set; }

    // The included files being read, innermost last: the depth the reader
    // had inside each, the ifs open where it was included, and its name. An
    // if belongs to the file that opens it: one an included file leaves open
    // would drop the text of the file that includes it.
    private readonly List<(int ReaderDepth, int Frames, string File)> _includes = new();

    private int IncludeFloor => _includes.Count == 0 ? 0 : _includes[^1].Frames;

    /// <summary>The reader starts an included file; <paramref name="readerDepth"/>
    /// is the number of included files it is in from here.</summary>
    internal void EnterInclude(int readerDepth, string file) => _includes.Add((readerDepth, _frames.Count, file));

    /// <summary>Before a clause is taken, with the number of included files
    /// the reader is in: each included file that ended with ifs open is
    /// given to <paramref name="leftOpen"/> with their number, and they are
    /// closed.</summary>
    internal void LeaveEndedIncludes(int readerDepth, Action<string, int> leftOpen)
    {
        while (_includes.Count > 0 && readerDepth < _includes[^1].ReaderDepth)
        {
            var (_, frames, file) = _includes[^1];
            _includes.RemoveAt(_includes.Count - 1);
            if (_frames.Count <= frames) continue;
            leftOpen(file, _frames.Count - frames);
            _frames.RemoveRange(frames, _frames.Count - frames);
        }
    }

    /// <summary>At the end of the text: the number of ifs still open, which
    /// are closed.</summary>
    internal int CloseAtEnd()
    {
        int open = _frames.Count;
        _frames.Clear();
        return open;
    }

    /// <summary>Takes the answer the reader's goal gave for <see cref="Pending"/>.</summary>
    internal void Resolve(bool holds)
    {
        Pending = null;
        if (!_pendingIsElif) { _frames.Add((holds, holds)); return; }
        var top = _frames[^1];
        _frames[^1] = (holds, top.AnyTaken || holds);
    }

    private void Defer(Term condition, bool elif)
    {
        Pending = condition;
        _pendingIsElif = elif;
    }

    // The answer without running the program, or null for a condition only a
    // goal answers, when the reader runs those.
    private bool? Answer(Term condition)
    {
        if (!_context.RunsUnknown) return Holds(condition);
        _unknown = false;
        bool holds = Holds(condition);
        return _unknown ? null : holds;
    }

    // Set by a condition Holds cannot answer while the reader runs those.
    private bool _unknown;

    private bool Holds(Term condition) => condition switch
    {
        AtomTerm { Name: "true" } => true,
        AtomTerm { Name: "fail" or "false" } => false,
        // Left to right, as a goal runs: a side reached that only a goal
        // answers makes the whole a goal's.
        CompoundTerm { Functor: ",", Args: [var a, var b] } => Holds(a) && Holds(b),
        CompoundTerm { Functor: ";", Args: [var a, var b] } => Holds(a) || Holds(b),
        CompoundTerm { Functor: "\\+" or "not", Args: [var a] } => !Holds(a),
        CompoundTerm { Functor: "current_predicate", Args: [var indicator] } => PredicateExists(indicator),
        CompoundTerm { Functor: "predicate_property", Args: [var head, var property] } =>
            PredicateHas(condition, head, property),
        CompoundTerm { Functor: "exists_source", Args: [var spec] } => SourceExists(spec),
        CompoundTerm { Functor: "current_prolog_flag", Args: [AtomTerm flag, var value] } => FlagIs(flag.Name, value),
        // What a define leaves in a condition: two terms, or two numbers.
        CompoundTerm { Functor: "=" or "==", Args: [var a, var b] } when IsGround(a) && IsGround(b) => a.Equals(b),
        CompoundTerm { Functor: "\\=" or "\\==", Args: [var a, var b] } when IsGround(a) && IsGround(b) => !a.Equals(b),
        CompoundTerm { Functor: "<" or ">" or "=<" or ">=" or "=:=" or "=\\=", Args: [var a, var b] } c
            when NumberOf(a) is double x && NumberOf(b) is double y => c.Functor switch
            {
                "<" => x < y,
                ">" => x > y,
                "=<" => x <= y,
                ">=" => x >= y,
                "=:=" => x == y,
                _ => x != y,
            },
        _ => Unsupported(condition),
    };

    private static bool IsGround(Term t)
    {
        if (t is VarTerm) return false;
        if (t is CompoundTerm c)
            foreach (Term arg in c.Args)
                if (!IsGround(arg)) return false;
        return true;
    }

    // The value of an expression of numbers: an integer a double holds
    // exactly, a float, and the four operations over them.
    private static double? NumberOf(Term t)
    {
        switch (t)
        {
            case IntTerm { Value: > -(1L << 53) and < 1L << 53 } i: return i.Value;
            case FloatTerm f: return f.Value;
            case CompoundTerm { Functor: "-" or "+", Args: [var inner] } sign:
                return NumberOf(inner) is double n ? (sign.Functor == "-" ? -n : n) : null;
            case CompoundTerm { Functor: "+" or "-" or "*" or "/", Args: [var a, var b] } op
                    when NumberOf(a) is double x && NumberOf(b) is double y:
                if (op.Functor == "/" && y == 0) return null;
                double r = op.Functor switch { "+" => x + y, "-" => x - y, "*" => x * y, _ => x / y };
                return double.IsFinite(r) ? r : null;
            default: return null;
        }
    }

    private bool PredicateExists(Term indicator)
    {
        if (indicator is not CompoundTerm { Functor: "/", Args: [AtomTerm name, IntTerm arity] }) return false;
        int fid = FunctorTable.Intern(AtomTable.Intern(name.Name, permanent: true).Id, (int)arity.Value);
        return Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)
            || _context.Prelude(name.Name, (int)arity.Value)
            || _context.PredicateKnown(name.Name, (int)arity.Value);
    }

    // The answer predicate_property/2 gives with the file loaded up to the
    // directive: a predicate defined or declared further down is not there yet
    // (SWI and SICStus answer the same). Built-in wins over dynamic over
    // static, and a prelude predicate the program defines is its own.
    private bool PredicateHas(Term condition, Term head, Term property)
    {
        while (head is CompoundTerm { Functor: ":", Args: [AtomTerm { Name: "user" }, var inner] })
            head = inner;
        string name;
        int arity;
        switch (head)
        {
            case AtomTerm a: name = a.Name; arity = 0; break;
            case CompoundTerm c when c.Functor != ":": name = c.Functor; arity = c.Args.Length; break;
            default: return Unsupported(condition);
        }
        int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        bool own = _context.PredicateKnown(name, arity);
        bool builtIn = Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)
            || PrologEngine.IsControlConstructFid(fid)
            || (!own && _context.Prelude(name, arity));
        bool defined = builtIn || own;
        bool dynamic = !builtIn && _context.Dynamic(name, arity);
        return property switch
        {
            VarTerm or AtomTerm { Name: "defined" } => defined,
            AtomTerm { Name: "built_in" } => builtIn,
            AtomTerm { Name: "dynamic" } => dynamic,
            AtomTerm { Name: "static" } => defined && !builtIn && !dynamic,
            AtomTerm { Name: "multifile" } => defined && _context.Multifile(name, arity),
            _ => Unsupported(condition),
        };
    }

    private bool SourceExists(Term spec) => spec switch
    {
        CompoundTerm { Functor: "library", Args: [AtomTerm library] } =>
            _context.LibraryKnown(library.Name)
            || CompatLibraries.TryGet(library.Name, out _)
            || LibraryBundles.IsEngineLibrary(library.Name),
        AtomTerm file => _context.FileExists(file.Name) || _context.FileExists(file.Name + ".pl"),
        _ => false,
    };

    private bool FlagIs(string flag, Term value)
    {
        PrologFlags flags = _context.Flags;
        string? actual = flag switch
        {
            "bounded" => "false",
            "dialect" => "shumway",
            "double_quotes" => flags.DoubleQuotes.ToString().ToLowerInvariant(),
            "unknown" => flags.Unknown,
            "occurs_check" => flags.OccursCheck,
            "verbose" => flags.Verbose,
            _ => null,   // a flag this does not know: the condition cannot hold
        };
        return actual is not null && value is AtomTerm v && v.Name == actual;
    }

    private bool Unsupported(Term condition)
    {
        // Under arity_compat a condition that is none of the known forms is
        // false, with no message, as in that dialect's compiler: a test of a
        // name no define gave is how a program leaves a part out.
        if (_context.Flags.ArityCompat) return false;
        if (_context.RunsUnknown) { _unknown = true; return false; }
        _context.Unsupported(condition);
        return false;
    }

    /// <summary>Keeps <paramref name="flags"/> as a <c>set_prolog_flag/2</c>
    /// directive leaves the ones a condition reads, for a reader that does not
    /// run the directive itself (file-at-a-time compilation).</summary>
    internal static void NoteFlag(PrologFlags flags, Term flag, Term value)
    {
        if (flag is not AtomTerm { Name: var name } || value is not AtomTerm { Name: var v }) return;
        switch (name)
        {
            case "double_quotes":
                flags.DoubleQuotes = v switch
                {
                    "codes" => DoubleQuotesMode.Codes,
                    "chars" => DoubleQuotesMode.Chars,
                    "atom" => DoubleQuotesMode.Atom,
                    "string" => DoubleQuotesMode.String,
                    _ => flags.DoubleQuotes,
                };
                break;
            case "unknown" when v is "error" or "fail" or "warning":
                flags.Unknown = v;
                break;
            case "occurs_check" when v is "true" or "false" or "error":
                flags.OccursCheck = v;
                break;
            case "verbose" when v is "normal" or "silent":
                flags.Verbose = v;
                break;
            case "arity_compat" when v == "true":
                flags.TurnOnArityCompat();
                break;
        }
    }
}
