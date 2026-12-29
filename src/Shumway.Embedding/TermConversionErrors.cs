using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>A term that does not convert to the C# type asked for. The host
/// gets the .NET exception it derives from; inside a query, <c>catch/3</c> gets
/// the ISO error.</summary>
internal interface ITermConversionError
{
    PrologRuntimeException AsPrologError();
}

internal sealed class TermTypeException : InvalidCastException, ITermConversionError
{
    private readonly string _expected;
    private readonly Term _got;

    public TermTypeException(string expected, Term got, string message) : base(message)
        => (_expected, _got) = (expected, got);

    public PrologRuntimeException AsPrologError() => _got is VarTerm
        ? new PrologRuntimeException("instantiation_error")
        : new PrologRuntimeException("type_error", _expected, (object)_got);

    /// <summary>The type a term of the class <paramref name="ast"/> has.</summary>
    public static string TypeOf(Type ast)
        => ast == typeof(AtomTerm) ? "atom"
            : ast == typeof(CompoundTerm) ? "compound"
            : ast == typeof(IntTerm) || ast == typeof(BigIntTerm) ? "integer"
            : ast == typeof(FloatTerm) ? "float"
            : ast == typeof(RationalTerm) ? "rational"
            : ast == typeof(VarTerm) ? "variable" : "text";
}

internal sealed class TermRangeException : OverflowException, ITermConversionError
{
    private readonly bool _negative;

    public TermRangeException(System.Numerics.BigInteger value, string message) : base(message)
        => _negative = value.Sign < 0;

    public PrologRuntimeException AsPrologError()
        => new("representation_error", _negative ? "min_integer" : "max_integer");
}
