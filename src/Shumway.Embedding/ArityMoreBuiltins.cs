using System.Globalization;
using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

// What the term, bit, date and file name predicates of library(arity_compat)
// are built on (ADR-040, Arity amendment). None raises: an argument they
// cannot take fails the call.
public static partial class MetaBuiltins
{
    internal static void RegisterArityMore()
    {
        BuiltinsRegistry.Register("$arity_eq", 2, ArityEq);
        BuiltinsRegistry.Register("$arity_int32", 2, ArityInt32);
        BuiltinsRegistry.Register("$arity_date_day", 4, ArityDateDay);
        BuiltinsRegistry.Register("$arity_pfname", 5, ArityPfname);
        BuiltinsRegistry.Register("$arity_getenv", 2, ArityGetEnv);
        BuiltinsRegistry.Register("$arity_fold_case", 2, ArityFoldCase);
        BuiltinsRegistry.Register("$arity_command_string", 1, ArityCommandString);
        BuiltinsRegistry.Register("$arity_reset_op", 0, ArityResetOp);
        BuiltinsRegistry.Register("$arity_float_bytes", 2, ArityFloatBytes);
        BuiltinsRegistry.Register("$arity_seek", 4, StreamBuiltins.AritySeek);
    }

    /// <summary><c>'$arity_eq'(X, Y)</c>, for eq/2: X and Y are the same
    /// object. Two atoms or two integers of one value are; two terms built
    /// apart are not, whatever they hold.</summary>
    public static bool ArityEq(Activation engine)
    {
        Cell a = ResolveLocal(engine, engine.GetRegister(0));
        Cell b = ResolveLocal(engine, engine.GetRegister(1));
        // A whole number is an integer in the dialect, however it is held.
        if (TryArityNumber(engine, a, out ArityNumber x) && !x.IsFloat)
            return TryArityNumber(engine, b, out ArityNumber y) && !y.IsFloat && x.Integer == y.Integer;
        if (a.Tag != b.Tag) return false;
        return a.Tag switch
        {
            Tag.Atom => a.AsAtomId == b.AsAtomId,
            Tag.Float => a.FloatPairedIndex == b.FloatPairedIndex,
            Tag.Ref or Tag.AttVar or Tag.Str or Tag.Lis or Tag.Pstr => a.AsHeapIndex == b.AsHeapIndex,
            _ => false,
        };
    }

    /// <summary><c>'$arity_int32'(+Number, -Integer)</c>: the integer of 32
    /// bits Number is, as the bit predicates take it.</summary>
    public static bool ArityInt32(Activation engine)
        => TryArityInt32(engine, 0, out int value) && engine.UnifyRegisterWithCell(1, Cell.Int(value));

    private static bool TryArityInt32(Activation engine, int register, out int value)
    {
        value = 0;
        if (!TryArityNumber(engine, ResolveLocal(engine, engine.GetRegister(register)), out ArityNumber n)
            || n.IsFloat || n.Integer < int.MinValue || n.Integer > int.MaxValue)
            return false;
        value = (int)n.Integer;
        return true;
    }

    /// <summary><c>'$arity_date_day'(+Year, +Month, +Day, -WeekDay)</c>, for
    /// date_day/2: 0 for a Sunday to 6 for a Saturday. A month or a day out of
    /// its range counts on into the next or the one before.</summary>
    public static bool ArityDateDay(Activation engine)
    {
        if (!TryArityInt32(engine, 0, out int year) || !TryArityInt32(engine, 1, out int month)
            || !TryArityInt32(engine, 2, out int day))
            return false;
        // The day number of the Gregorian calendar, with divisions that round down.
        static long Floor(long a, long b) => (a - ((a % b + b) % b)) / b;
        long a = Floor(14 - month, 12), y = (long)year + 4800 - a, m = month + 12 * a - 3;
        long number = day + Floor(153 * m + 2, 5) + 365 * y + Floor(y, 4) - Floor(y, 100) + Floor(y, 400) - 32045;
        long weekDay = ((number + 1) % 7 + 7) % 7;
        return engine.UnifyRegisterWithCell(3, Cell.Int(weekDay));
    }

    /// <summary><c>'$arity_pfname'(+File, ?Prefix, ?Name, ?Extension, ?HasExt)</c>,
    /// for pfname/5. The prefix ends at the last <c>\</c>, <c>/</c> or
    /// <c>:</c>, the extension starts after the last dot of what follows, and
    /// HasExt is the code of <c>y</c> or of <c>n</c>.</summary>
    public static bool ArityPfname(Activation engine)
    {
        Cell file = ResolveLocal(engine, engine.GetRegister(0));
        string text;
        if (file.Tag == Tag.Atom) text = AtomTable.GetById(file.AsAtomId)?.Name ?? "";
        else if (file.Tag is Tag.Int or Tag.BigInt or Tag.Float) text = "";
        else return false;
        int cut = text.LastIndexOfAny(PathSeparators) + 1;
        string rest = text.Substring(cut);
        int dot = rest.LastIndexOf('.');
        string name = dot < 0 ? rest : rest.Substring(0, dot);
        string extension = dot < 0 ? "" : rest.Substring(dot + 1);
        return UnifyTextAtom(engine, 1, text.Substring(0, cut))
            && UnifyTextAtom(engine, 2, name)
            && UnifyTextAtom(engine, 3, extension)
            && engine.UnifyRegisterWithCell(4, Cell.Int(dot < 0 ? 'n' : 'y'));
    }

    private static readonly char[] PathSeparators = { '\\', '/', ':' };

    /// <summary><c>'$arity_getenv'(+Name, ?Value)</c>, for getEnvVar/2: fails
    /// for a variable the environment does not have.</summary>
    public static bool ArityGetEnv(Activation engine)
    {
        Cell name = ResolveLocal(engine, engine.GetRegister(0));
        if (name.Tag != Tag.Atom) return false;
        string? value;
        try { value = Environment.GetEnvironmentVariable(AtomTable.GetById(name.AsAtomId)?.Name ?? ""); }
        catch (Exception e) when (e is ArgumentException or System.Security.SecurityException) { return false; }
        return value is not null && UnifyTextAtom(engine, 1, value);
    }

    /// <summary><c>'$arity_fold_case'(+Term, -Folded)</c>, for compare/4:
    /// Term with the letters A to Z of its atoms and functors in lower case.</summary>
    public static bool ArityFoldCase(Activation engine)
    {
        Term term = MaterializeRegister(engine, 0);
        return engine.UnifyRegisterWithCell(1, Materializer.MaterializeAsCell(engine, FoldCase(term)));
    }

    // The last argument in a loop: a list costs no depth.
    private static Term FoldCase(Term term)
    {
        if (term is AtomTerm atom)
        {
            string lower = LowerAscii(atom.Name);
            return ReferenceEquals(lower, atom.Name) ? term : new AtomTerm(lower);
        }
        if (term is not CompoundTerm root) return term;
        var spine = new List<(string Functor, Term[] Args)>();
        Term current = root;
        while (current is CompoundTerm { Args.Length: > 0 } c)
        {
            var args = new Term[c.Args.Length];
            for (int i = 0; i < args.Length - 1; i++) args[i] = FoldCase(c.Args[i]);
            spine.Add((LowerAscii(c.Functor), args));
            current = c.Args[^1];
        }
        Term result = FoldCase(current);
        for (int k = spine.Count - 1; k >= 0; k--)
        {
            spine[k].Args[^1] = result;
            result = new CompoundTerm(spine[k].Functor, spine[k].Args);
        }
        return result;
    }

    private static string LowerAscii(string text)
    {
        int at = 0;
        while (at < text.Length && text[at] is not (>= 'A' and <= 'Z')) at++;
        if (at == text.Length) return text;
        char[] chars = text.ToCharArray();
        for (; at < chars.Length; at++)
            if (chars[at] is >= 'A' and <= 'Z') chars[at] = (char)(chars[at] + 32);
        return new string(chars);
    }

    /// <summary><c>'$arity_command_string'(-Text)</c>, for command_string/1:
    /// the command line of the process.</summary>
    public static bool ArityCommandString(Activation engine)
    {
        string line;
        try { line = Environment.CommandLine; }
        catch (Exception e) when (e is NotSupportedException or PlatformNotSupportedException) { line = ""; }
        return UnifyTextAtom(engine, 0, line);
    }

    /// <summary><c>'$arity_reset_op'</c>, for reset_op/0: the operators a
    /// program starts with, those of the dialect under arity_compat.</summary>
    public static bool ArityResetOp(Activation engine)
    {
        if (engine.Host is not PrologEngine host) return false;
        host.ResetOperators();
        return true;
    }

    /// <summary><c>'$arity_float_bytes'(?Float, ?Bytes)</c>: a number and the
    /// eight bytes of its IEEE double, the low one first. From a list of
    /// eight codes, the float; otherwise the list of the number's bytes.</summary>
    public static bool ArityFloatBytes(Activation engine)
    {
        if (TryReadCodeList(engine, engine.GetRegister(1)) is { Length: 8 } codes)
        {
            long bits = 0;
            for (int i = 7; i >= 0; i--)
            {
                if (codes[i] > 255) return false;
                bits = (bits << 8) | codes[i];
            }
            return engine.UnifyRegisterWithHeapAt(0, engine.MakeFloat(BitConverter.Int64BitsToDouble(bits)));
        }
        Cell number = ResolveLocal(engine, engine.GetRegister(0));
        double value;
        if (number.Tag == Tag.Float) value = Cell.DecodeFloat(number, engine.GetHeap(number.FloatPairedIndex));
        else if (TryArityNumber(engine, number, out ArityNumber n)) value = (double)n.Integer;
        else return false;
        long written = BitConverter.DoubleToInt64Bits(value);
        var text = new System.Text.StringBuilder(8);
        for (int i = 0; i < 8; i++) text.Append((char)((written >> (8 * i)) & 0xFF));
        return UnifyCodesList(engine, regOut: 1, text.ToString());
    }
}
