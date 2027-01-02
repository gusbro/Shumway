using System;
using System.Collections.Generic;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-040: predicates of Arity/Prolog32 that <c>library(arity_compat)</c>
/// defines for terms, bits, dates, file names, the recorded database by
/// position, hash tables, and files read and written by position and by
/// bytes. Each answer of the table is the one of Arity/Prolog32; none of the
/// predicates raises.</summary>
public sealed class ArityMorePredicatesTests : IDisposable
{
    /// <summary>A goal, and what <c>writeq(X)</c> prints after it. The goals
    /// run in order in one engine: some record what the next ones read.</summary>
    public static readonly TheoryData<string, string> Goals = new()
    {
        { @"arg0(0,f(a,b,c),X)", @"a" },
        { @"arg0(2,f(a,b,c),X)", @"c" },
        { @"arg0(3,f(a,b,c),X)", @"FAILS" },
        { @"arg0(-1,f(a,b,c),X)", @"FAILS" },
        { @"arg0(N,f(a,b,c),b),X=N", @"FAILS" },
        { @"arg0(0,[a,b],X)", @"a" },
        { @"arg0(1,[a,b],X)", @"[ b ]" },
        { @"arg0(0,a,X)", @"FAILS" },
        { @"arg0(a,f(a),X)", @"FAILS" },
        { @"arg0(0,f(a,b,c),a),X=yes", @"yes" },
        { @"arg0(1.0,f(a,b,c),X)", @"b" },
        { @"argrep(f(a,b,c),2,z,X)", @"f(a,z,c)" },
        { @"argrep(f(a,b,c),0,z,X)", @"FAILS" },
        { @"argrep(f(a,b,c),4,z,X)", @"FAILS" },
        { @"argrep(a,1,z,X)", @"FAILS" },
        { @"argrep([a,b],1,z,X)", @"[ z,b ]" },
        { @"argrep([a,b],2,z,X)", @"[ a|z ]" },
        { @"argrep(f(a,b,c),2,z,f(a,z,c)),X=yes", @"yes" },
        { @"argrep(f(a),a,z,X)", @"FAILS" },
        { @"argrep(T,1,z,X)", @"FAILS" },
        { @"term_concat(f,[a,b],X)", @"f(a,b)" },
        { @"term_concat(f,[],X)", @"f" },
        { @"term_concat(f,a,X)", @"f(a)" },
        { @"term_concat(f(x),[a,b],X)", @"f(a,b)" },
        { @"term_concat(f(x),b,X)", @"f(b)" },
        { @"term_concat(1,[a],X)", @"FAILS" },
        { @"term_concat('.',[a,b],X)", @"[ a|b ]" },
        { @"term_concat(F,[a],X)", @"FAILS" },
        { @"term_concat(f,[a,b],f(a,b)),X=yes", @"yes" },
        { @"term_concat(g(1,2),[3],X)", @"g(3)" },
        { @"term_concat(f,g(a),X)", @"f(a)" },
        { @"eq(a,a),X=yes", @"yes" },
        { @"eq(f(a),f(a)),X=yes", @"FAILS" },
        { @"eq(A,A),X=yes", @"yes" },
        { @"eq(A,B),X=yes", @"FAILS" },
        { @"eq(1,1),X=yes", @"yes" },
        { @"eq(1,1.0),X=yes", @"yes" },
        { @"eq(1.5,1.5),X=yes", @"FAILS" },
        { @"eq(""ab"",""ab""),X=yes", @"FAILS" },
        { @"eq($ab$,ab),X=yes", @"yes" },
        { @"T=f(a),eq(T,T),X=yes", @"yes" },
        { @"T=f(a),U=T,eq(T,U),X=yes", @"yes" },
        { @"T=[a],eq(T,T),X=yes", @"yes" },
        { @"eq([],[]),X=yes", @"yes" },
        { @"compare(X,a,'A',1)", @"=" },
        { @"compare(X,a,'A',0)", @">" },
        { @"compare(X,a,'B',1)", @"<" },
        { @"compare(X,'B',a,1)", @">" },
        { @"compare(X,'B',a,0)", @"<" },
        { @"compare(X,f(a),f('A'),1)", @"=" },
        { @"compare(X,""ab"",""AB"",1)", @">" },
        { @"compare(X,abc,'ABD',1)", @"<" },
        { @"compare(X,1,2,1)", @"<" },
        { @"compare(X,a,a,2)", @"FAILS" },
        { @"compare(X,a,b,x)", @"FAILS" },
        { @"compare(X,'é','É',1)", @">" },
        { @"compare(X,$ab$,'AB',1)", @"=" },
        { @"compare(X,[a],['A'],1)", @"=" },
        { @"compare(X,a,'A')", @">" },
        { @"compare(X,f(a),a)", @">" },
        { @"bit_count(7,X)", @"3" },
        { @"bit_count(0,X)", @"0" },
        { @"bit_count(-1,X)", @"32" },
        { @"bit_count(255,X)", @"8" },
        { @"bit_count(2147483647,X)", @"31" },
        { @"bit_count(1.0,X)", @"1" },
        { @"bit_count(1.5,X)", @"FAILS" },
        { @"bit_count(a,X)", @"FAILS" },
        { @"bit_count(7,3),X=yes", @"yes" },
        { @"bit_lit(0,1),X=yes", @"yes" },
        { @"bit_lit(1,1),X=yes", @"FAILS" },
        { @"bit_lit(0,2),X=yes", @"FAILS" },
        { @"bit_lit(31,-1),X=yes", @"yes" },
        { @"bit_lit(32,-1),X=yes", @"FAILS" },
        { @"bit_lit(-1,1),X=yes", @"FAILS" },
        { @"bit_lit(33,2),X=yes", @"FAILS" },
        { @"bit_lit(a,1),X=yes", @"FAILS" },
        { @"bit_unlit(0,1),X=yes", @"FAILS" },
        { @"bit_unlit(1,1),X=yes", @"yes" },
        { @"bit_unlit(32,1),X=yes", @"FAILS" },
        { @"bit_unlit(40,1),X=yes", @"FAILS" },
        { @"get_bit(0,5,X)", @"1" },
        { @"get_bit(1,5,X)", @"0" },
        { @"get_bit(2,5,X)", @"1" },
        { @"get_bit(31,-1,X)", @"1" },
        { @"get_bit(32,1,X)", @"FAILS" },
        { @"get_bit(33,2,X)", @"FAILS" },
        { @"get_bit(-1,5,X)", @"FAILS" },
        { @"get_bit(B,5,1),X=B", @"FAILS" },
        { @"get_bit(0,5,1),X=yes", @"yes" },
        { @"set_bit(1,1,5,X,O)", @"7" },
        { @"set_bit(1,1,5,N,X)", @"0" },
        { @"set_bit(0,0,5,X,O)", @"4" },
        { @"set_bit(0,0,5,N,X)", @"1" },
        { @"set_bit(31,1,0,X,O)", @"-2147483648" },
        { @"set_bit(32,1,0,X,O)", @"FAILS" },
        { @"set_bit(2,2,0,X,O)", @"4" },
        { @"set_bit(2,7,0,X,O)", @"4" },
        { @"set_bit(2,-1,0,X,O)", @"4" },
        { @"set_bit(2,a,0,X,O)", @"FAILS" },
        { @"set_bits(0,15,5,X)", @"5" },
        { @"set_bits(255,15,5,X)", @"245" },
        { @"set_bits(255,15,0,X)", @"240" },
        { @"set_bits(0,15,255,X)", @"15" },
        { @"set_bits(-1,255,0,X)", @"-256" },
        { @"set_bits(0,-1,-1,X)", @"-1" },
        { @"set_bits(1.0,15,5,X)", @"5" },
        { @"set_bits(a,15,5,X)", @"FAILS" },
        { @"date_day(date(2024,1,1),X)", @"1" },
        { @"date_day(date(2000,2,29),X)", @"2" },
        { @"date_day(date(1999,12,31),X)", @"5" },
        { @"date_day(date(2027,1,2),X)", @"6" },
        { @"date_day(date(1980,1,1),X)", @"2" },
        { @"date_day(date(1900,1,1),X)", @"1" },
        { @"date_day(date(2100,3,1),X)", @"1" },
        { @"date_day(date(2024,13,1),X)", @"3" },
        { @"date_day(date(2024,2,30),X)", @"5" },
        { @"date_day(date(2024,0,1),X)", @"5" },
        { @"date_day(date(2024,1,0),X)", @"0" },
        { @"date_day(date(24,1,1),X)", @"1" },
        { @"date_day(date(1800,1,1),X)", @"3" },
        { @"date_day(date(2024,1,1),1),X=yes", @"yes" },
        { @"date_day(date(Y,1,1),X)", @"FAILS" },
        { @"date_day(d(2024,1,1),X)", @"FAILS" },
        { @"date_day(date(2024.0,1,1),X)", @"1" },
        { @"date_day(date(9999,12,31),X)", @"5" },
        { @"date_day(date(1,1,1),X)", @"1" },
        { @"pfname($c:\dir\sub\file.txt$,P,N,E,H),X=r(P,N,E,H)", @"r('c:\dir\sub\',file,txt,121)" },
        { @"pfname($file.txt$,P,N,E,H),X=r(P,N,E,H)", @"r('',file,txt,121)" },
        { @"pfname($file$,P,N,E,H),X=r(P,N,E,H)", @"r('',file,'',110)" },
        { @"pfname($c:file.ari$,P,N,E,H),X=r(P,N,E,H)", @"r('c:',file,ari,121)" },
        { @"pfname($\dir\file.$,P,N,E,H),X=r(P,N,E,H)", @"r('\dir\',file,'',121)" },
        { @"pfname($c:\dir\$,P,N,E,H),X=r(P,N,E,H)", @"r('c:\dir\','','',110)" },
        { @"pfname($.hidden$,P,N,E,H),X=r(P,N,E,H)", @"r('','',hidden,121)" },
        { @"pfname($$,P,N,E,H),X=r(P,N,E,H)", @"r('','','',110)" },
        { @"pfname($a.b\c$,P,N,E,H),X=r(P,N,E,H)", @"r('a.b\',c,'',110)" },
        { @"pfname(X0,$c:\d\$,$f$,$txt$,H),X=r(X0,H)", @"FAILS" },
        { @"pfname(X0,$c:\d\$,$f$,$txt$,`y),X=r(X0)", @"FAILS" },
        { @"pfname(X0,$c:\d$,$f$,$.txt$,`y),X=r(X0)", @"FAILS" },
        { @"pfname(X0,$$,$f$,$$,H),X=r(X0,H)", @"FAILS" },
        { @"pfname($file.txt$,P,N,$txt$,`y),X=r(P,N)", @"r('',file)" },
        { @"pfname($file.txt$,P,N,$.txt$,H),X=r(P,N,H)", @"FAILS" },
        { @"pfname(file,P,N,E,H),X=r(P,N,E,H)", @"r('',file,'',110)" },
        { @"pfname(12,P,N,E,H),X=r(P,N,E,H)", @"r('','','',110)" },
        { @"getEnvVar($NOSUCHVAR_ZZ$,X)", @"FAILS" },
        { @"getEnvVar(V,X)", @"FAILS" },
        { @"system(write/1),X=yes", @"yes" },
        { @"system(write),X=yes", @"FAILS" },
        { @"system(write(_)),X=yes", @"FAILS" },
        { @"system(nosuch/1),X=yes", @"FAILS" },
        { @"system(nosuch),X=yes", @"FAILS" },
        { @"system(is/2),X=yes", @"yes" },
        { @"system(recordz/3),X=yes", @"yes" },
        { @"assertz(usr1(a)),system(usr1/1),X=yes", @"FAILS" },
        { @"reset_op,X=yes", @"yes" },
        { @"op(700,xfx,===),reset_op,ifthenelse(current_op(P,T,===),X=still(P,T),X=gone)", @"gone" },
        { @"T=f(A,B,A),varnames(T),X=T", @"f(A,B,A)" },
        { @"T=f(A,g(B),[C|D]),varnames(T),X=T", @"f(A,g(B),[ C|D ])" },
        { @"varnames(a),X=yes", @"yes" },
        { @"T=f(A),varnames(T),A==B,X=yes", @"FAILS" },
        { @"T=f(A,B),varnames(T),atom(A),X=A", @"FAILS" },
        { @"T=f(_),varnames(T),X=T", @"f(A)" },
        { @"recordz(k2,a,_),recordz(k2,b,_),recordz(k2,c,_),nth_ref(k2,1,R),instance(R,X)", @"a" },
        { @"nth_ref(k2,2,R),instance(R,X)", @"b" },
        { @"nth_ref(k2,3,R),instance(R,X)", @"c" },
        { @"nth_ref(k2,4,R),instance(R,X)", @"FAILS" },
        { @"nth_ref(k2,-1,R),instance(R,X)", @"c" },
        { @"nth_ref(k2,1,R),mth_ref(R,1,R2),instance(R2,X)", @"b" },
        { @"nth_ref(k2,2,R),mth_ref(R,-1,R2),instance(R2,X)", @"a" },
        { @"nth_ref(k2,3,R),mth_ref(R,1,R2),instance(R2,X)", @"FAILS" },
        { @"nth_ref(k2,1,R),mth_ref(R,-1,R2),instance(R2,X)", @"FAILS" },
        { @"nth_ref(k2,1,R),mth_ref(R,0,R2),instance(R2,X)", @"a" },
        { @"nth_ref(k2,1,R),mth_ref(R,2,R2),instance(R2,X)", @"c" },
        { @"recorded_nth(k2,1,X,_)", @"a" },
        { @"recorded_nth(k2,3,X,_)", @"c" },
        { @"recorded_nth(k2,4,X,_)", @"FAILS" },
        { @"nth_ref(k2,2,R),findall(T,recorded_ref(R,1,T,_),X)", @"[ c ]" },
        { @"recordz(k3,f(1),_),recordz(k3,g(2),_),recordz(k3,f(3),_),recorded_terms(k3,f(_),X)", @"[ f(1),f(3) ]" },
        { @"recorded_terms(k3,_,X)", @"[ f(1),g(2),f(3) ]" },
        { @"recorded_terms(k3,h(_),X)", @"[]" },
        { @"recorded_terms(nokey_zz,_,X)", @"FAILS" },
        { @"recordz(k4,c,_),recordz(k4,a,_),recordz(k4,b,_),recordz(k4,a,_),sortkey(k4),recorded_terms(k4,_,X)", @"[ a,a,b,c ]" },
        { @"recordz(k5,f(2,x),_),recordz(k5,1,_),recordz(k5,b,_),recordz(k5,f(1,y),_),recordz(k5,1.5,_),sortkey(k5),recorded_terms(k5,_,X)", @"[ 1,1.5,b,f(1,y),f(2,x) ]" },
        { @"sortkey(nokey_zz),X=yes", @"yes" }
    };

    // Not Directory.CreateTempSubdirectory: the suite builds for .NET Framework too.
    private readonly string _dir = NewDir();

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "shum-arity-more" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // A goal that fails leaves its file open until the engine goes.
    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private string PathOf(string name) => Path.Combine(_dir, name).Replace('\\', '/');

    private static (PrologEngine Engine, StringWriter Out) Engine()
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output, Error = new StringWriter() };
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString("loaded.\n");
        return (e, output);
    }

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    [Fact]
    public void EachPredicate_AnswersAsTheDialectDoes()
    {
        var (e, output) = Engine();
        var wrong = new List<string>();
        foreach (object[] row in Goals)
        {
            string goal = (string)row[0], expected = (string)row[1];
            output.GetStringBuilder().Clear();
            string printed;
            try { printed = e.Query($"{goal}, writeq(X).").Success ? output.ToString() : "FAILS"; }
            catch (Exception ex) { printed = "raises " + ex.Message; }
            if (printed != expected) wrong.Add($"{goal}: {printed}, not {expected}");
        }
        Assert.True(wrong.Count == 0, wrong.Count + " differ:\n" + string.Join("\n", wrong));
    }

    [Fact]
    public void TheRecordedDatabase_IsWalkedInBothDirectionsAndFromAReference()
    {
        var (e, output) = Engine();
        Holds(e, "recordz(k, a, _), recordz(k, b, _), recordz(k, c, _).");
        Holds(e, @"\+ ( recorded(k, 1, T, _), write(T), fail ), write('/'), \+ ( recorded(k, 0, T, _), write(T), fail ).");
        Assert.Equal("abc/cba", output.ToString());
        output.GetStringBuilder().Clear();
        Holds(e, @"nth_ref(k, 2, R), \+ ( recorded_ref(R, 1, T, _), write(T), fail ), write('/'), "
            + @"nth_ref(k, 3, S), \+ ( recorded_ref(S, 0, T, _), write(T), fail ).");
        Assert.Equal("c/ba", output.ToString());
        Holds(e, "nth_ref(k, 1, R), mth_ref(R, 2, R2), instance(R2, c), mth_ref(R2, -1, R3), instance(R3, b), mth_ref(R, 0, R4), R4 == R.");
        Holds(e, @"nth_ref(k, 3, R), \+ mth_ref(R, 1, _), nth_ref(k, 1, F), \+ mth_ref(F, -1, _).");
        Holds(e, @"recorded_nth(k, 2, b, _), \+ recorded_nth(k, _, b, _), \+ recorded_nth(k, 0, _, _).");
    }

    [Fact]
    public void AHashTable_LosesTheTermRemoved_AndIsDefinedOnce()
    {
        var (e, output) = Engine();
        Holds(e, "recordh(t, k, v1), recordh(t, k, v2), recordh(t, j, v3), recordh(t, k, f(1)), recordh(t, k, f(2)).");
        Holds(e, @"removeh(t, k, v2), \+ removeh(t, k, zz), \+ removeh(t, none, _), \+ removeh(other, k, _).");
        Holds(e, "removeh(t, k, f(X)), X == 1, removeh(t, K, v3), K == j.");
        Holds(e, @"\+ ( retrieveh(t, k, T), write(T), fail ).");
        Assert.Equal("v1f(2)", output.ToString());
        // On backtracking it removes the next one.
        Holds(e, @"\+ ( removeh(t, k, _), fail ), \+ retrieveh(t, k, _).");
        Holds(e, @"defineh(fresh, 16), \+ defineh(fresh, 16), recordh(fresh, k, v), retrieveh(fresh, k, v).");
        Holds(e, @"recordh(used, k, v), \+ defineh(used, 16), \+ defineh(bad, many).");
    }

    [Fact]
    public void NumbersAndTextFields_AreWrittenByteForByte()
    {
        string f = PathOf("fields.bin");
        var (e, _) = Engine();
        Holds(e, $"create(H, '{f}'), write_int8(H, 65), write_int8(H, 255), write_int16(H, 258), write_int16(H, -2), "
            + "write_int32(H, 16909060), write_int32(H, -2), write_float(H, 1.5), write_ascib(H, $hello$), "
            + "write_asciw(H, $wide$), write_asciz(H, $zero$), write_asciz_field(H, 6, $fld$), write_asciz_field(H, 3, $toolong$), "
            + "write_int8(H, 300), write_int8(H, -1), close(H).");
        Assert.Equal(
            "41 FF 02 01 FE FF 04 03 02 01 FE FF FF FF 00 00 00 00 00 00 F8 3F 05 68 65 6C 6C 6F 04 00 77 69 64 65 "
            + "7A 65 72 6F 66 6C 64 00 00 00 74 6F 6F 01 2C FF FF",
            BitConverter.ToString(File.ReadAllBytes(f)).Replace('-', ' '));
        Holds(e, $@"create(H, '{f}'), \+ write_int8(H, a), \+ write_int8(H, 1.5), \+ write_ascib(H, f(x)), \+ write_float(H, a), close(H).");
        Assert.Empty(File.ReadAllBytes(f));
    }

    [Fact]
    public void NumbersAndTextFields_AreReadFromTheirBytes()
    {
        string f = PathOf("read.bin");
        var bytes = new List<byte> { 0xFE, 0xFF, 0x80, 0x7F, 0xFE, 0xFF, 0xFF, 0xFF };
        bytes.AddRange(BitConverter.GetBytes(-0.1));
        bytes.AddRange(new byte[] { 5, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o', 4, 0, (byte)'w', (byte)'i', (byte)'d', (byte)'e' });
        bytes.AddRange(new byte[] { (byte)'z', (byte)'e', (byte)'r', (byte)'o', 0, (byte)'f', (byte)'l', (byte)'d', 0, 0, 0, (byte)'x' });
        File.WriteAllBytes(f, bytes.ToArray());
        var (e, _) = Engine();
        Holds(e, $"open(H, '{f}', r), read_int16(H, A), read_int8(H, B), read_int8(H, C), read_int32(H, D), read_float(H, F), "
            + "read_ascib(H, T1), read_asciw(H, T2), read_asciz(H, T3), read_asciz_field(H, 6, T4), read_int8(H, L), "
            + @"\+ read_int8(H, _), \+ read_int16(H, _), \+ read_int32(H, _), \+ read_float(H, _), \+ read_asciz(H, _), close(H), "
            + "[A, B, C, D] == [65534, 128, 127, -2], F =:= -0.1, [T1, T2, T3, T4] == [hello, wide, zero, fld], L == 120.");
        // A text that is given is compared.
        Holds(e, $@"open(H, '{f}', r), read_int16(H, 65534), \+ read_int8(H, 1), close(H).");
    }

    [Fact]
    public void AFile_IsReadByPosition()
    {
        string f = PathOf("text.txt");
        File.WriteAllBytes(f, System.Text.Encoding.ASCII.GetBytes("abc def\nsecond line\nx"));
        var (e, _) = Engine();
        Holds(e, $"open(H, '{f}', r), seek(H, 4, bof, P), get0(H, C), seek(H, 0, current, P2), seek(H, -1, eof, P3), get0(H, C3), "
            + "seek(H, 2, current, P4), seek(H, 0, eof, P5), seek(H, 1.0, bof, P6), "
            + @"\+ seek(H, -5, bof, _), \+ seek(H, 0, middle, _), \+ seek(H, a, bof, _), "
            + @"seek(H, 100, bof, P7), \+ get0(H, _), close(H), "
            + "[P, C, P2, P3, C3, P4, P5, P6, P7] == [4, 100, 5, 20, 120, 23, 21, 1, 100].");
        Holds(e, $"open(H, '{f}', r), read_string(H, 3, A), read_string(H, 6, B), read_string(H, 100, C), read_string(H, 5, D), "
            + "read_string(H, 0, E), close(H), A == abc, atom_length(B, 6), atom_length(C, 12), D == '', E == ''.");
        // A file written through the handle that seek moved.
        string g = PathOf("written.bin");
        Holds(e, $"create(H, '{g}'), write_int32(H, 0), seek(H, 1, bof, _), write_int8(H, 7), seek(H, 0, eof, End), End == 4, close(H).");
        Assert.Equal(new byte[] { 0, 7, 0, 0 }, File.ReadAllBytes(g));
    }

    [Fact]
    public void TheInputAndTheOutput_GoToAFileForOneGoal()
    {
        string input = PathOf("in.txt"), output = PathOf("out.txt");
        File.WriteAllBytes(input, System.Text.Encoding.ASCII.GetBytes("abc"));
        var (e, said) = Engine();
        // It succeeds whatever the goal does, and keeps none of its bindings.
        Holds(e, $"stdout('{output}', (write(inside), X = 1)), var(X), telling(T), T == user, write(after).");
        Assert.Equal("inside", File.ReadAllText(output));
        Assert.Equal("after", said.ToString());
        Holds(e, $"stdout('{output}', (write(x), fail)), stdout('{output}', throw(oops)).");
        Holds(e, $"stdin('{input}', (get0(A), get0(B), put(A), put(B))), seeing(S), S == user.");
        Holds(e, $"stdinout('{input}', '{output}', (get0(A), put(A), get0(B), put(B))).");
        Assert.Equal("ab", File.ReadAllText(output));
        Holds(e, $"open(H, '{input}', r), see_h(H), get0(A), A == 0'a, seen.");
        Holds(e, $"create(H, '{output}'), tell_h(H), write(through), told.");
        Assert.Equal("through", File.ReadAllText(output));
        Holds(e, $@"\+ see_h(nothing_open), \+ tell_h(nothing_open).");
    }

    [Fact]
    public void AFile_IsFoundInTheWorkingDirectoryOrInThePath()
    {
        string f = PathOf("here.txt");
        File.WriteAllText(f, "x");
        var (e, _) = Engine();
        Holds(e, $"p_open(H, '{f}', r), get0(H, C), C == 0'x, close(H).");
        Holds(e, @"\+ p_open(_, 'no such file anywhere.zzz', r).");
        Holds(e, "command_string(Line), atom(Line), getEnvVar('PATH', Path), atom(Path).");
    }

    [Fact]
    public void WithoutTheLibrary_TheNamesAreNotDefined()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        Assert.True(e.Query("catch(arg0(0, f(a), _), error(existence_error(procedure, _), _), true).").Success);
    }
}
