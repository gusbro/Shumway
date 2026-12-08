using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public static partial class MetaBuiltins
{
    // ============================================================================
    // expand_term/2 (DCG expansion exposed).
    // ============================================================================

    public static bool ExpandTerm2(Activation engine)
    {
        Term input = MaterializeRegister(engine, 0);
        Term result;
        if (input is CompoundTerm { Functor: "-->", Args.Length: 2 })
        {
            // Wrap as a DcgRule clause, run the same transform consult
            // uses, take the expanded clause's term back. The resulting
            // term is shaped as `:- (Head', Body')` for the user.
            var clause = new Shumway.Compiler.Ast.Clause(
                Shumway.Compiler.Ast.ClauseKind.DcgRule, input,
                new Shumway.Compiler.Lexer.SourcePosition(0, 0, 0));
            // Mirror what a consult into this engine would produce (the
            // fail-fast hoist is off under debug codegen).
            bool failFast = (engine.Host as PrologEngine)?.Flags.DebugCodegen != true;
            var transformed = Shumway.Compiler.Parsing.DcgTransform.Apply(new[] { clause }, failFast);
            result = transformed[0].Term;
        }
        else
        {
            result = input;
        }
        Cell cell = Materializer.MaterializeAsCell(engine, result);
        return engine.UnifyRegisterWithCell(1, cell);
    }

    // ============================================================================
    // file_list/1,2 (Arity-Prolog database dump).
    // ============================================================================

    public static bool FileList1(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "file_list/1");
        string path = RequireAtomPath(engine, register: 0, builtin: "file_list/1");
        var fids = host.ListablePredicates().Select(p => p.FunctorId).ToList();
        WritePredicatesToFile(host, path, fids);
        return true;
    }

    public static bool FileList2(Activation engine)
    {
        PrologEngine host = RequireHost(engine, "file_list/2");
        string path = RequireAtomPath(engine, register: 0, builtin: "file_list/2");
        Term spec = MaterializeRegister(engine, 1);
        var fids = ResolveFileListSpec(host, spec);
        WritePredicatesToFile(host, path, fids);
        return true;
    }

    private static List<int> ResolveFileListSpec(PrologEngine host, Term spec)
    {
        var requested = new List<(string Name, int Arity)>();
        // Accept Name/Arity directly, or a [..] list of them.
        if (spec is CompoundTerm { Functor: "/", Args.Length: 2 } single)
        {
            requested.Add(ParsePredicateIndicator(single));
        }
        else if (spec is CompoundTerm { Functor: ".", Args.Length: 2 } || spec is AtomTerm { Name: "[]" })
        {
            Term cursor = spec;
            while (cursor is CompoundTerm { Functor: ".", Args.Length: 2 } cons)
            {
                if (cons.Args[0] is not CompoundTerm { Functor: "/", Args.Length: 2 } pi)
                    throw new ShumwayPrologException(
                        IsoError.TypeError("predicate_indicator", cons.Args[0]));
                requested.Add(ParsePredicateIndicator(pi));
                cursor = cons.Args[1];
            }
            if (cursor is not AtomTerm { Name: "[]" })
                throw new ShumwayPrologException(
                    IsoError.TypeError("list", spec));
        }
        else
        {
            throw new ShumwayPrologException(
                IsoError.TypeError("predicate_indicator_or_list", spec));
        }

        // Map (Name, Arity) → matching fids (across modules; a local pred
        // is stored as <module>$<name> so demangle when comparing).
        var fids = new List<int>();
        foreach (var (name, arity) in requested)
        {
            foreach (var (fid, _) in host.ListablePredicates())
            {
                var (atomId, fidArity) = FunctorTable.Lookup(fid);
                if (fidArity != arity) continue;
                string mangled = AtomTable.GetById(atomId)?.Name ?? "";
                if (mangled == name || PrologEngine.DemangleLocalName(mangled) == name)
                    fids.Add(fid);
            }
        }
        return fids;
    }

    private static (string Name, int Arity) ParsePredicateIndicator(CompoundTerm pi)
    {
        if (pi.Args[0] is not AtomTerm nameAtom)
            throw new ShumwayPrologException(
                IsoError.TypeError("predicate_indicator", pi));
        if (pi.Args[1] is not IntTerm arityInt)
            throw new ShumwayPrologException(
                IsoError.TypeError("predicate_indicator", pi));
        return (nameAtom.Name, (int)arityInt.Value);
    }

    private static void WritePredicatesToFile(PrologEngine host, string path, IList<int> fids)
    {
        // A consult reads it back in the default encoding.
        using var sw = Shumway.Builtins.StreamBuiltins.WholeFileWriter(
            host.ResolvePath(path), host.Flags.DefaultTextEncoding);
        // Emit `:- dynamic Name/Arity.` for any dynamic predicate in the
        // list so a re-consult preserves the declaration (under
        // implicit_dynamic=true the directive isn't strictly required,
        // but it documents intent and works regardless of the flag).
        var dynamicFids = new HashSet<int>();
        foreach (int fid in fids)
        {
            if (host.IsDynamic(fid)) dynamicFids.Add(fid);
        }
        foreach (int fid in dynamicFids)
        {
            var (atomId, arity) = FunctorTable.Lookup(fid);
            string name = PrologEngine.DemangleLocalName(
                AtomTable.GetById(atomId)?.Name ?? "");
            sw.WriteLine($":- dynamic {name}/{arity}.");
        }
        if (dynamicFids.Count > 0) sw.WriteLine();
        foreach (int fid in fids)
        {
            foreach (var clause in host.ClausesForListing(fid))
                ClausePortrayer.Print(sw, clause.Term, host.Flags.ArityCompat);
        }
    }

    /// <summary>Arity's <c>directory(+Path, -Name, -Mode, -Time, -Date, -Size)</c>.
    /// Path says which files: a name or a pattern (<c>*</c> for any run of
    /// characters, <c>?</c> for any one), with or without a folder before
    /// it. Gives the entries that match, by name, and fails when none does,
    /// which is how a program asks whether a file is there. Arity has no
    /// exceptions: a Path that is no atom, or a folder that cannot be read,
    /// fails too.</summary>
    public static bool Directory6(Activation engine)
    {
        Cell spec = MaterializeRegisterAsCell(engine, 0);
        if (spec.Tag != Tag.Atom) return false;
        string path = AtomTable.GetById(spec.AsAtomId)?.Name ?? "";
        // The last component is the name or the pattern; before it, the
        // folder, the current one when there is none ("C:name" is drive C's).
        int cut = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        string folder, pattern;
        if (cut >= 0)
        {
            folder = path.Substring(0, cut + 1);
            pattern = path.Substring(cut + 1);
        }
        else if (path.Length > 1 && path[1] == ':')
        {
            folder = path.Substring(0, 2);
            pattern = path.Substring(2);
        }
        else
        {
            folder = ".";
            pattern = path;
        }
        if (pattern.Length == 0) return false;
        var entries = new List<System.IO.FileSystemInfo>();
        try
        {
            string osFolder = engine.OsPath(folder);
            if (!System.IO.Directory.Exists(osFolder)) return false;
            foreach (var info in new System.IO.DirectoryInfo(osFolder).EnumerateFileSystemInfos())
                if (MatchesFileSpec(info.Name, pattern)) entries.Add(info);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException
                                    or ArgumentException or NotSupportedException
                                    or System.Security.SecurityException)
        {
            return false;
        }
        if (entries.Count == 0) return false;
        entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        int returnPc = engine.BuiltinReturnPc;
        return IndexEnumCursor.Start(engine, entries.Count, 6, returnPc,  // arity 6 (directory/6)
            (e, i) => Directory6Unify(e, entries, i));
    }

    private static bool Directory6Unify(
        Activation engine, List<System.IO.FileSystemInfo> entries, int index)
    {
        var info = entries[index];
        // Arity-style mode bits: ReadOnly=1, Hidden=2, System=4,
        // Directory=16, Archive=32 — .NET FileAttributes uses the
        // same numeric values so a masked cast works directly.
        const int ModeMask = 1 | 2 | 4 | 16 | 32;
        int mode = (int)info.Attributes & ModeMask;
        var t = info.LastWriteTime;
        long size = info is System.IO.FileInfo f ? f.Length : 0L;
        int nameAid = AtomTable.Intern(info.Name, permanent: false).Id;
        // As time/1 and date/1 give them: time(Hours, Minutes, Seconds,
        // Hundredths) and date(Year, Month, Day).
        Term time = new CompoundTerm("time", new Term[]
        {
            new IntTerm(t.Hour), new IntTerm(t.Minute), new IntTerm(t.Second), new IntTerm(t.Millisecond / 10),
        });
        Term date = new CompoundTerm("date", new Term[]
        {
            new IntTerm(t.Year), new IntTerm(t.Month), new IntTerm(t.Day),
        });

        if (!engine.UnifyRegisterWithCell(1, Cell.Atom(nameAid))) return false;
        if (!engine.UnifyRegisterWithCell(2, Cell.Int(mode))) return false;
        if (!engine.UnifyRegisterWithCell(3, Materializer.MaterializeAsCell(engine, time))) return false;
        if (!engine.UnifyRegisterWithCell(4, Materializer.MaterializeAsCell(engine, date))) return false;
        if (!engine.UnifyRegisterWithCell(5, Cell.Int(size))) return false;
        return true;
    }

    /// <summary>Whether a file name matches a file specification as DOS
    /// reads one: <c>*</c> stands for any run of characters and <c>?</c> for
    /// any one, a letter matches in either case, <c>name.*</c> takes a name
    /// with no extension too, and a specification ending in a dot takes only
    /// those.</summary>
    internal static bool MatchesFileSpec(string name, string spec)
    {
        bool plain = name.IndexOf('.') < 0;
        if (plain && spec.EndsWith(".*", StringComparison.Ordinal))
            return MatchesWildcards(name, spec.Substring(0, spec.Length - 2));
        if (spec.EndsWith(".", StringComparison.Ordinal))
            return plain && MatchesWildcards(name, spec.Substring(0, spec.Length - 1));
        return MatchesWildcards(name, spec);
    }

    // No recursion: a mismatch after a star goes back to the star, which
    // takes one more character.
    private static bool MatchesWildcards(string name, string spec)
    {
        int n = 0, s = 0, star = -1, taken = 0;
        while (n < name.Length)
        {
            if (s < spec.Length && spec[s] == '*')
            {
                star = s++;
                taken = n;
            }
            else if (s < spec.Length
                     && (spec[s] == '?' || char.ToUpperInvariant(spec[s]) == char.ToUpperInvariant(name[n])))
            {
                n++;
                s++;
            }
            else if (star >= 0)
            {
                s = star + 1;
                n = ++taken;
            }
            else return false;
        }
        while (s < spec.Length && spec[s] == '*') s++;
        return s == spec.Length;
    }
}
