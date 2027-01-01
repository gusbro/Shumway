using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Compiler.Ast;

namespace Shumway.Compiler.Parsing;

/// <summary>
/// ISO 7.4.2.7 <c>:- include(File)</c>: the directive stands for the Prolog
/// text of File, as if that text were written where the directive is. The
/// consult and the separate compiler read it with the same
/// <see cref="ClauseReader"/> (<see cref="ClauseReader.Include"/>) at the
/// point their clause loop reaches the directive, after conditional
/// compilation has kept it. So the included text parses with the operators,
/// flags and module in force there, and what its directives change is in
/// force for the text after it, in either file.
///
/// <para>Only where the text comes from is the included file's own: a
/// relative name in it resolves against its directory, and a diagnostic
/// about it names it. And its conditional compilation: an <c>:- if</c> is
/// closed in the file that opens it, so one a file leaves open is reported
/// and closed at its end.</para>
/// </summary>
public static class SourceInclusion
{
    /// <summary>True for an <c>:- include(File)</c> directive, with the
    /// term that names the file.</summary>
    public static bool IsIncludeDirective(Clause clause, out Term spec)
    {
        spec = null!;
        if (clause.Kind != ClauseKind.Directive) return false;
        if (clause.Term is not CompoundTerm { Functor: ":-", Args: [CompoundTerm { Functor: "include", Args: [var arg] }] })
            return false;
        spec = arg;
        return true;
    }

    /// <summary>The full path of the file <paramref name="spec"/> names, or
    /// null with the formal ISO error why not. An atom or a string is a file
    /// name: a relative one resolves against <paramref name="baseDir"/> (the
    /// process directory when null), and one with no extension that is not a
    /// file is tried with <c>.pl</c>. <c>library(Name)</c> is asked of
    /// <paramref name="library"/>. <paramref name="exists"/> answers for the
    /// disk when given.</summary>
    public static string? Resolve(Term spec, string? baseDir, Func<string, string?>? library,
        out Term? error, Func<string, bool>? exists = null)
    {
        error = null;
        switch (spec)
        {
            case VarTerm:
            case CompoundTerm { Functor: "library", Args: [VarTerm] }:
                error = new AtomTerm("instantiation_error");
                return null;
            case AtomTerm or StringTerm:
            {
                string name = spec is AtomTerm a ? a.Name : ((StringTerm)spec).Content;
                string? path = Existing(name, baseDir, exists);
                if (path is null) error = Existence(spec);
                return path;
            }
            case CompoundTerm { Functor: "library", Args: [AtomTerm lib] }:
            {
                string? path = library?.Invoke(lib.Name);
                if (path is null) error = Existence(spec);
                return path;
            }
            default:
                error = new CompoundTerm("domain_error", new[] { (Term)new AtomTerm("source_sink"), spec });
                return null;
        }
    }

    /// <summary>The file <paramref name="name"/> names, relative to
    /// <paramref name="dir"/>, or null when there is none.</summary>
    public static string? Existing(string name, string? dir, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        try
        {
            string resolved = Shumway.Core.PrologPath.IsRooted(name)
                ? name
                : Path.Combine(dir ?? Directory.GetCurrentDirectory(), name);
            if (!exists(resolved) && !Path.HasExtension(resolved))
                resolved += ".pl";
            return exists(resolved) ? Path.GetFullPath(resolved) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                   or NotSupportedException or UnauthorizedAccessException)
        {
            return null;   // a name no file can have
        }
    }

    /// <summary>The formal error for including <paramref name="file"/> while
    /// its text is being read: it would include itself without end. Null
    /// when it is not among <paramref name="open"/>.</summary>
    public static Term? Cycle(Term spec, string file, IEnumerable<string?> open)
    {
        foreach (string? f in open)
            if (f is not null && SameFile(f, file))
                return new CompoundTerm("permission_error", new[]
                    { (Term)new AtomTerm("input"), new AtomTerm("source_sink"), spec });
        return null;
    }

    private static bool SameFile(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>A lexer over the text of <paramref name="file"/>, whose
    /// positions name it.</summary>
    public static Lexer.Lexer LexerFor(string file, PrologFlags flags)
        => LexerFor(file, Shumway.Core.TextFile.ReadAllText(file, flags.DefaultTextEncoding), flags);

    public static Lexer.Lexer LexerFor(string file, string text, PrologFlags flags)
        => new(text,
               flags.CharConversionEnabled ? flags.CharConversion : null)
           { FileId = Shumway.Core.DebugSiteTable.InternFile(file) };

    /// <summary><c>error(Formal, include/1)</c>.</summary>
    public static Term Ball(Term formal)
        => new CompoundTerm("error", new[]
        {
            formal,
            new CompoundTerm("/", new Term[] { new AtomTerm("include"), new IntTerm(1) }),
        });

    private static Term Existence(Term spec)
        => new CompoundTerm("existence_error", new[] { (Term)new AtomTerm("source_sink"), spec });
}
