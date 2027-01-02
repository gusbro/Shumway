using System.Collections.Generic;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: <c>int_text/2</c>, <c>float_text/3</c> and <c>name/2</c>
/// under <c>arity_compat</c>. A number of <c>int_text/2</c> and of
/// <c>name/2</c> is an integer; <c>float_text/3</c> writes as its format says
/// and fails for a format it does not know; a text that is given is read and
/// compared by value. Each answer is the one of Arity/Prolog32, which raises
/// nothing: what it cannot take fails.</summary>
public sealed class ArityNumberTextTests
{
    /// <summary>A goal, and what <c>writeq(X)</c> prints after it.</summary>
    public static readonly TheoryData<string, string> Goals = new()
    {
        { @"int_text(X,$12$)", @"12" },
        { @"int_text(X,$ 12$)", @"12" },
        { @"int_text(X,$12 $)", @"12" },
        { @"int_text(X,$+12$)", @"FAILS" },
        { @"int_text(X,$-12$)", @"-12" },
        { @"int_text(X,$- 12$)", @"-12" },
        { @"int_text(X,$12abc$)", @"FAILS" },
        { @"int_text(X,$$)", @"FAILS" },
        { @"int_text(X,$ $)", @"FAILS" },
        { @"int_text(X,$0x1F$)", @"FAILS" },
        { @"int_text(X,$1e3$)", @"FAILS" },
        { @"int_text(X,$12.0$)", @"FAILS" },
        { @"int_text(X,$1.5$)", @"FAILS" },
        { @"int_text(X,$2147483647$)", @"2147483647" },
        { @"int_text(X,$007$)", @"7" },
        { @"int_text(X,$1 2$)", @"FAILS" },
        { @"int_text(X,$12.$)", @"FAILS" },
        { @"int_text(X,$0'a$)", @"FAILS" },
        { @"int_text(X,$abc$)", @"FAILS" },
        { @"int_text(X,abc)", @"FAILS" },
        { @"int_text(X,12)", @"FAILS" },
        { @"int_text(X,""12"")", @"FAILS" },
        { @"int_text(12,X)", @"'12'" },
        { @"int_text(-12,X)", @"'-12'" },
        { @"int_text(1.5,X)", @"FAILS" },
        { @"int_text(12,$012$),X=yes", @"yes" },
        { @"int_text(12,$12 $),X=yes", @"yes" },
        { @"int_text(12,$ 12$),X=yes", @"yes" },
        { @"int_text(12,$13$),X=yes", @"FAILS" },
        { @"int_text(12,$12.0$),X=yes", @"FAILS" },
        { @"int_text(a,X)", @"FAILS" },
        { @"int_text(X,Y)", @"FAILS" },
        { @"int_text(3000000000.0,X)", @"FAILS" },
        { @"float_text(1234.5678,X,scientific(3))", @"'1.23E3'" },
        { @"float_text(1234.5678,X,scientific(0))", @"'1E3'" },
        { @"float_text(1234.5678,X,scientific(1))", @"'1.E3'" },
        { @"float_text(1234.5678,X,scientific(2))", @"'1.2E3'" },
        { @"float_text(1234.5678,X,scientific(10))", @"'1.234567800E3'" },
        { @"float_text(1234.5678,X,scientific(20))", @"FAILS" },
        { @"float_text(0.000123,X,scientific(3))", @"'1.23E-4'" },
        { @"float_text(-1234.5678,X,scientific(3))", @"'-1.23E3'" },
        { @"float_text(12,X,scientific(3))", @"'1.2E1'" },
        { @"float_text(1.0e100,X,scientific(3))", @"'1.00E100'" },
        { @"float_text(9.996,X,scientific(3))", @"'1.000E1'" },
        { @"float_text(3,X,fixed(2))", @"'3.00'" },
        { @"float_text(3,X,fixed(0))", @"'3'" },
        { @"float_text(3,X,general)", @"'3.0'" },
        { @"float_text(3.5,X,general)", @"'3.5'" },
        { @"float_text(1.0e15,X,general)", @"'1.0E15'" },
        { @"float_text(1.0e-5,X,general)", @"'0.00001'" },
        { @"float_text(0.1,X,general)", @"'0.1'" },
        { @"float_text(123456789.123,X,general)", @"'123456789.12'" },
        { @"float_text(2.5,X,fixed(0))", @"'2'" },
        { @"float_text(3.5,X,fixed(0))", @"'4'" },
        { @"float_text(-0.5,X,fixed(0))", @"'-0'" },
        { @"float_text(-0.4,X,fixed(0))", @"'-0'" },
        { @"float_text(0.4,X,fixed(0))", @"'0'" },
        { @"float_text(-1.5,X,fixed(0))", @"'-2'" },
        { @"float_text(0.125,X,fixed(2))", @"'0.12'" },
        { @"float_text(0.375,X,fixed(2))", @"'0.38'" },
        { @"float_text(2.345,X,fixed(2))", @"'2.35'" },
        { @"float_text(1.005,X,fixed(2))", @"'1.00'" },
        { @"float_text(-0.001,X,fixed(2))", @"'-0.00'" },
        { @"float_text(1234567.891,X,fixed(2))", @"'1234567.89'" },
        { @"float_text(1.0e15,X,fixed(2))", @"'1000000000000000.00'" },
        { @"float_text(1.0e20,X,fixed(2))", @"'100000000000000000000.00'" },
        { @"float_text(1.5,X,fixed(20))", @"FAILS" },
        { @"float_text(1.5,X,fixed(30))", @"FAILS" },
        { @"float_text(1.5,X,fixed(-1))", @"FAILS" },
        { @"float_text(1.5,X,fixed(a))", @"FAILS" },
        { @"float_text(1.5,X,fixed(1.0))", @"'1.5'" },
        { @"float_text(1.5,X,foo)", @"FAILS" },
        { @"float_text(1.5,X,_)", @"FAILS" },
        { @"float_text(1.5,X,fixed)", @"FAILS" },
        { @"float_text(1.5,X,scientific)", @"FAILS" },
        { @"float_text(1.5,X,scientific(-1))", @"FAILS" },
        { @"float_text(X,$1e3$,general)", @"1000" },
        { @"float_text(X,$1.5$,general)", @"1.5" },
        { @"float_text(X,$1.5$,fixed(2))", @"1.5" },
        { @"float_text(X,$1.5$,foo)", @"1.5" },
        { @"float_text(X,$1.5$,_)", @"1.5" },
        { @"float_text(X,$12$,general)", @"12" },
        { @"float_text(X,$ 1.5$,general)", @"FAILS" },
        { @"float_text(X,$1.5 $,general)", @"1.5" },
        { @"float_text(X,$-1.5$,general)", @"-1.5" },
        { @"float_text(X,$+1.5$,general)", @"FAILS" },
        { @"float_text(X,$1.5E3$,general)", @"1500" },
        { @"float_text(X,$1.5e-3$,general)", @"0.0015" },
        { @"float_text(X,$.5$,general)", @"0.5" },
        { @"float_text(X,$5.$,general)", @"5" },
        { @"float_text(X,$abc$,general)", @"FAILS" },
        { @"float_text(X,$$,general)", @"FAILS" },
        { @"float_text(X,$1,5$,general)", @"1" },
        { @"float_text(X,$0x10$,general)", @"16" },
        { @"float_text(1.5,$1.50$,general),X=yes", @"yes" },
        { @"float_text(1.5,$1.5$,general),X=yes", @"yes" },
        { @"float_text(1.5,$1.50$,fixed(2)),X=yes", @"yes" },
        { @"float_text(1.5,$1.5$,fixed(2)),X=yes", @"yes" },
        { @"float_text(a,X,general)", @"FAILS" },
        { @"float_text(X,Y,general)", @"FAILS" },
        { @"name(X,""1.5"")", @"'1.5'" },
        { @"name(X,""12"")", @"12" },
        { @"name(X,""-12"")", @"-12" },
        { @"name(X,"" 12"")", @"12" },
        { @"name(X,""12 "")", @"12" },
        { @"name(X,""+12"")", @"'+12'" },
        { @"name(X,""012"")", @"12" },
        { @"name(X,""1e3"")", @"'1e3'" },
        { @"name(X,""abc"")", @"abc" },
        { @"name(X,"""")", @"''" },
        { @"name(X,""0x10"")", @"'0x10'" },
        { @"name(1.5,X)", @"FAILS" },
        { @"name(12,X)", @"[ 49,50 ]" },
        { @"name(-12,X)", @"[ 45,49,50 ]" },
        { @"name(abc,X)", @"[ 97,98,99 ]" },
        { @"name(12,""12""),X=yes", @"yes" },
        { @"name(12,""012""),X=yes", @"yes" },
        { @"name('12',X)", @"[ 49,50 ]" },
        { @"name(X,""12""),integer(X)", @"12" },
        { @"name(X,""-12""),integer(X)", @"-12" },
        { @"name(X,""1.5""),atom(X)", @"'1.5'" },
        { @"float_text(9876.5,X,scientific(0))", @"'9E3'" },
        { @"float_text(9876.5,X,scientific(1))", @"'1.0E4'" },
        { @"float_text(9876.5,X,scientific(2))", @"'9.9E3'" },
        { @"float_text(5678.0,X,scientific(1))", @"'6.E3'" },
        { @"float_text(0.00987,X,scientific(1))", @"'1.0E-2'" },
        { @"float_text(0.00987,X,scientific(2))", @"'9.9E-3'" },
        { @"float_text(12.5,X,scientific(3))", @"'1.25E1'" },
        { @"float_text(12.5,X,scientific(5))", @"'1.2500E1'" },
        { @"float_text(120,X,scientific(5))", @"'1.20E2'" },
        { @"float_text(12,X,scientific(1))", @"'1.E1'" },
        { @"float_text(12,X,scientific(5))", @"'1.2E1'" },
        { @"float_text(100,X,scientific(3))", @"'1.00E2'" },
        { @"float_text(7,X,scientific(3))", @"'7.E0'" },
        { @"float_text(-12,X,scientific(3))", @"'-1.2E1'" },
        { @"float_text(1.5,X,scientific(3))", @"'1.50E0'" },
        { @"float_text(1.25,X,scientific(2))", @"'1.2E0'" },
        { @"float_text(1.35,X,scientific(2))", @"'1.4E0'" },
        { @"float_text(2.5,X,scientific(1))", @"'2.E0'" },
        { @"float_text(0.5,X,scientific(3))", @"'5.00E-1'" },
        { @"float_text(1234.5678,X,scientific(15))", @"'1.23456780000000E3'" },
        { @"float_text(1234.5678,X,scientific(16))", @"FAILS" },
        { @"float_text(1234.5678,X,scientific(17))", @"FAILS" },
        { @"float_text(1234.5678,X,scientific(18))", @"FAILS" },
        { @"float_text(1234.5678,X,scientific(19))", @"FAILS" },
        { @"float_text(1.5,X,fixed(15))", @"'1.500000000000000'" },
        { @"float_text(1.5,X,fixed(16))", @"FAILS" },
        { @"float_text(1.5,X,fixed(17))", @"FAILS" },
        { @"float_text(1.5,X,fixed(18))", @"FAILS" },
        { @"float_text(1.5,X,fixed(19))", @"FAILS" },
        { @"float_text(0.1,X,fixed(19))", @"FAILS" },
        { @"float_text(1.0e-5,X,fixed(3))", @"'0.000'" },
        { @"float_text(123456789012345678.0,X,fixed(1))", @"'123456789012345680.0'" },
        { @"float_text(0,X,fixed(2))", @"'0.00'" },
        { @"float_text(0,X,general)", @"'0.0'" },
        { @"float_text(0.0,X,fixed(0))", @"'0'" },
        { @"float_text(-3,X,fixed(2))", @"'-3.00'" },
        { @"float_text(-3,X,general)", @"'-3.0'" },
        { @"float_text(2147483647,X,general)", @"'2147483647.0'" },
        { @"float_text(1.5,X,general(3))", @"FAILS" },
        { @"float_text(1.5,X,'general')", @"'1.5'" },
        { @"float_text(X,$1.5$,fixed(a))", @"1.5" },
        { @"float_text(X,$1e400$,general)", @"err" },
        { @"float_text(X,$1.5e$,general)", @"FAILS" },
        { @"float_text(X,$e5$,general)", @"FAILS" },
        { @"float_text(X,$-$,general)", @"FAILS" },
        { @"float_text(X,$-.5$,general)", @"-0.5" },
        { @"float_text(X,$1.5.2$,general)", @"1.5" },
        { @"float_text(X,$12abc$,general)", @"FAILS" },
        { @"float_text(X,$1.5abc$,general)", @"FAILS" },
        { @"float_text(X,$- 1.5$,general)", @"FAILS" },
        { @"float_text(X,$1 $,general)", @"1" },
        { @"float_text(X,1.5,general)", @"FAILS" },
        { @"float_text(X,""1.5"",general)", @"FAILS" },
        { @"float_text(2,$2.0$,general),X=yes", @"yes" },
        { @"float_text(2,$2$,general),X=yes", @"yes" },
        { @"float_text(2.5,$2.50$,general),X=yes", @"yes" },
        { @"float_text(2.5,$2.6$,general),X=yes", @"FAILS" },
        { @"float_text(2.5,$2.50$,fixed(1)),X=yes", @"yes" },
        { @"float_text(2.5,$abc$,general),X=yes", @"FAILS" },
        { @"int_text(X,$-0$)", @"0" },
        { @"int_text(X,$--5$)", @"FAILS" },
        { @"int_text(X,$5-$)", @"FAILS" },
        { @"int_text(3.0,X)", @"'3'" },
        { @"int_text(X,$	12$)", @"12" },
        { @"int_text(12,12),X=yes", @"FAILS" },
        { @"name(X,""- 12"")", @"-12" },
        { @"name(X,""-"")", @"-" },
        { @"name(X,""12a"")", @"'12a'" },
        { @"name(X,"" "")", @"' '" },
        { @"name(X,[])", @"''" },
        { @"name(X,Y)", @"FAILS" },
        { @"name(f(a),X)", @"FAILS" },
        { @"name(""ab"",X)", @"FAILS" }
    };

    private static (PrologEngine Engine, StringWriter Out) Engine()
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output };
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString("loaded.\n");
        return (e, output);
    }

    [Fact]
    public void ANumberAndItsText_AreRelatedAsInTheDialect()
    {
        var (e, output) = Engine();
        var wrong = new List<string>();
        foreach (object[] row in Goals)
        {
            string goal = (string)row[0], expected = (string)row[1];
            output.GetStringBuilder().Clear();
            string printed;
            try { printed = e.Query($"{goal}, writeq(X).").Success ? output.ToString() : "FAILS"; }
            catch (System.Exception ex) { printed = "raises " + ex.Message; }
            if (printed != expected) wrong.Add($"{goal}: {printed}, not {expected}");
        }
        Assert.True(wrong.Count == 0, wrong.Count + " differ:\n" + string.Join("\n", wrong));
    }

    // An integer past 32 bits stays the integer it is (ADR-015).
    [Fact]
    public void AnIntegerPast32Bits_IsKept()
    {
        var (e, _) = Engine();
        Assert.True(e.Query("int_text(X, '2147483648'), X =:= 2147483648, integer(X).").Success);
        Assert.True(e.Query("int_text(3000000000, T), T == '3000000000'.").Success);
        Assert.True(e.Query(@"name(X, ""99999999999""), integer(X), X =:= 99999999999.").Success);
    }

    [Fact]
    public void WithoutTheMode_NameReadsAnyNumber()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        Assert.True(e.Query("name(X, [0'1, 0'., 0'5]), float(X), name(1.5, L), atom_codes(A, L), A == '1.5'.").Success);
    }
}
